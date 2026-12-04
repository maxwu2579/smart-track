"""Completed, bounded template exports. Both file formats use the same recorded values."""
import csv
import io
import json
import tempfile
from dataclasses import dataclass, replace
from datetime import UTC, datetime, timedelta, timezone
from urllib.parse import quote

from openpyxl import Workbook
from sqlalchemy import func, select, text

from app.application import history, history_export as standard
from app.application.batches import BatchNotFoundError
from app.application.export_templates import ExportTemplateNotFoundError
from app.application.product_configuration import ProductNotFoundError
from app.domain.camera_fields import name_key
from app.domain.export_templates import NUMERIC_SOURCES
from app.infrastructure.models import Batch, ExportTemplate, Product


class ExportTemplateFormatMismatchError(Exception):
    def __init__(self):
        super().__init__("The template file format changed. Refresh templates and export again.")


@dataclass(frozen=True)
class TemplateExport:
    file: object
    rows: int
    generated_at: datetime
    blanks: tuple[dict, ...]


def zone_text(offset: int) -> str:
    hours, minutes = divmod(abs(offset), 60)
    return f"UTC{'+' if offset >= 0 else '-'}{hours:02d}:{minutes:02d}"


def values(scan, columns, offset):
    core = standard.core_values(scan)
    zone = timezone(timedelta(minutes=offset))
    for key, moment in (("recorded_at", scan.recorded_at), ("captured_at", scan.captured_at)):
        try:
            core[key] = moment.astimezone(zone).strftime("%Y-%m-%d %H:%M:%S")
        except OverflowError:
            raise history.StoredHistoryShapeError("a recorded time is outside the template time zone range") from None
    fields = {f"{item.source.lower()}:{name_key(item.name)}": item.value for item in scan.other_fields}
    return [core[column["source"]] if column["source"] in core else fields.get(column["source"], "") for column in columns]


def csv_text(value: str | int) -> str:
    text_value = str(value)
    if len(text_value) > standard.EXCEL_CELL_MAX:
        raise history.StoredHistoryShapeError("a recorded value is longer than an export cell holds")
    return "'" + text_value if standard._FORMULA_LIKE.match(text_value) else text_value


def blank_header(blanks) -> str | None:
    ordered = sorted((item for item in blanks if item["blank"]), key=lambda item: -item["blank"])
    if not ordered:
        return None
    return quote(json.dumps(dict(columns=ordered[:10], more=max(0, len(ordered) - 10)), ensure_ascii=False, separators=(",", ":")), safe="")


def export_template(database, filters, template_id, file_format, *, limit=standard.EXPORT_ROW_LIMIT):
    filters.validate()
    generated_at = datetime.now(UTC)
    target = tempfile.SpooledTemporaryFile(max_size=8 * 1024 * 1024)
    workbook = None
    writer_stream = None
    try:
        with database.session() as session:
            session.connection(execution_options={"isolation_level": "REPEATABLE READ"})
            session.execute(text("SET TRANSACTION READ ONLY"))
            template = session.get(ExportTemplate, template_id)
            if template is None or filters.factory_id is not None and template.factory_id != filters.factory_id:
                raise ExportTemplateNotFoundError()
            if template.file_format != file_format:
                raise ExportTemplateFormatMismatchError()
            filters = replace(filters, factory_id=template.factory_id)
            for identifier, model, error in ((filters.product_id, Product, ProductNotFoundError), (filters.batch_id, Batch, BatchNotFoundError)):
                if identifier is not None:
                    item = session.get(model, identifier)
                    if item is None or item.factory_id != template.factory_id:
                        raise error()
            query = history._query(filters)
            count = session.scalar(select(func.count()).select_from(query.order_by(None).subquery()))
            if count > limit:
                raise standard.ExportTooLargeError(count, limit)
            columns = template.columns
            blanks = [{"header": c["header"], "blank": 0} for c in columns]
            if file_format == "xlsx":
                workbook = Workbook(write_only=True)
                sheet = workbook.create_sheet("History")
                # Readable when opened, as the Standard workbook: fitted widths, the title row bold and kept in view, filters.
                fitted = standard.FittedSheet(sheet, [c["header"] for c in columns])
            else:
                writer_stream = io.TextIOWrapper(target, encoding="utf-8-sig", newline="")
                csv_writer = csv.writer(writer_stream, quoting=csv.QUOTE_ALL, lineterminator="\r\n")
                csv_writer.writerow([csv_text(c["header"]) for c in columns])
            rows = 0
            incomplete = 0
            for row in session.execute(query.execution_options(stream_results=True, yield_per=standard.FETCH_SIZE)):
                rows += 1
                if rows > limit:
                    raise standard.ExportTooLargeError(rows, limit)
                scan = history._scan(row, ())
                incomplete += bool(scan.camera_field_issues)
                cells = values(scan, columns, template.utc_offset_minutes)
                for index, (column, value) in enumerate(zip(columns, cells, strict=True)):
                    if (column["source"] == "batch" or ":" in column["source"]) and value == "":
                        blanks[index]["blank"] += 1
                if file_format == "xlsx":
                    fitted.append([standard.number_cell(sheet, value) if column["source"] in NUMERIC_SOURCES else standard.text_cell(sheet, value) for column, value in zip(columns, cells, strict=True)])
                else:
                    csv_writer.writerow([csv_text(value) for value in cells])
            if file_format == "xlsx":
                fitted.close()
                about = workbook.create_sheet("Export")
                about.column_dimensions["A"].width = 36
                about.column_dimensions["B"].width = 60
                metadata = [
                    ("Smart Track V2 History export", ""), ("Generated (UTC)", standard.utc_text(generated_at)),
                    ("Rows", rows), ("Row limit", limit), ("Pinned field columns", "Template-selected columns"),
                    *standard._describe(filters),
                    ("Note", "Only scans recorded with History ON are listed. Values are as recorded with each scan."),
                    ("Template", template.name), ("Template version", template.version_number),
                    ("Time zone", zone_text(template.utc_offset_minutes)), ("Scans with incomplete traceability", incomplete),
                ]
                metadata.extend(
                    (f"Blank cells: {item['header']}", item["blank"])
                    for column, item in zip(columns, blanks, strict=True)
                    if column["source"] == "batch" or ":" in column["source"]
                )
                for key, value in metadata:
                    about.append([standard.text_cell(about, key), standard.number_cell(about, value) if isinstance(value, int) else standard.text_cell(about, value)])
                workbook.save(target)
            else:
                writer_stream.flush()
                writer_stream.detach()
                writer_stream = None
        target.seek(0)
        return TemplateExport(target, rows, generated_at, tuple(item for item in blanks if item["blank"]))
    except BaseException:
        if writer_stream is not None:
            writer_stream.detach()
        target.close()
        if workbook is not None:
            for sheet in workbook.worksheets:
                sheet.close()
            workbook.close()
        raise
