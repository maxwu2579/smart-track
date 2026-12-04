"""Excel export of History (Phase 1.1G-M3-3A): the History query's rows as an .xlsx file.

The export is the History read (`app.application.history`) written to a workbook: the same
filters with the same validation, the same rows in the same order (only scans with a History row;
History OFF scans never appear), the same scan-time values (Product, Score Threshold of the scan's
own profile version, the immutable CAMERA and FIXED snapshots) and, with a Batch filter, the
Batch's CAMERA then FIXED columns pinned when the export is read. Nothing is recomputed and no
current configuration is substituted.

Bounded (owner decision D12): at most EXPORT_ROW_LIMIT rows. The matching rows are counted first,
in the same REPEATABLE READ, READ ONLY snapshot as the rows themselves; above the limit the export
is refused (`ExportTooLargeError`, HTTP 422 `export_too_large`) and no file is produced, never a
partial one.

Cells (P-22, P-23): every text is a text cell, never a formula, never a number or a date guessed
by Excel; text that Excel could read as a formula (leading = + - @, TAB, CR or LF) also carries the
quote prefix; characters XML cannot hold are written with the OOXML `_xHHHH_` escape (and a literal
`_x` sequence is escaped itself; CR too, which XML would turn into LF); a value longer than an
Excel cell holds is refused, never truncated; Camera Score and Score Threshold are text with their stored scale
("85.50"); Camera Count and Expected Count are whole numbers; times are text
`yyyy-MM-dd HH:mm:ss.fff` in Singapore time (UTC+08:00, EXCEL_ZONE). Written with openpyxl in write-only mode (P-24): rows stream from the
database and to a temporary file, so memory does not grow with the row count.
"""

import re
import tempfile
import unicodedata
from dataclasses import dataclass
from datetime import UTC, datetime, timedelta, timezone
from typing import IO

from openpyxl import Workbook
from openpyxl.cell import WriteOnlyCell
from openpyxl.cell.cell import ILLEGAL_CHARACTERS_RE
from openpyxl.styles import Font
from openpyxl.utils import get_column_letter
from openpyxl.worksheet._write_only import WriteOnlyWorksheet
from sqlalchemy import func, select, text

from app.application import history
from app.application.batches import BatchNotFoundError
from app.application.history import HistoryColumn, HistoryFilters, HistoryScan, StoredHistoryShapeError
from app.application.product_configuration import ProductNotFoundError
from app.domain.scan_event import RejectState
from app.domain.export_templates import CORE_SOURCES
from app.infrastructure.database import Database
from app.infrastructure.models import Batch, BatchFieldCatalog, Factory, Product

EXPORT_ROW_LIMIT = 100_000
TIME_FORMAT = "%Y-%m-%d %H:%M:%S.%f"
MISSING = "—"
FETCH_SIZE = 1_000
EXCEL_CELL_MAX = 32_767

# The History Excel (owner decision, 2026-12-03): times in Singapore time, UTC+08:00 all year (no daylight saving),
# and no Operator column in this no-login edition, which has no accounts to record. Only this workbook: the automatic
# SAP CSV exports and the export templates keep their own time zone and columns.
EXCEL_ZONE = timezone(timedelta(hours=8))
EXCEL_ZONE_LABEL = "UTC+08:00"
EXCEL_OPERATOR_COLUMN = False
# Column widths fit the title and the first FIT_ROWS rows, within FIT_MIN..FIT_MAX characters.
FIT_ROWS = 500
FIT_MIN = 8
FIT_MAX = 80

CORE_HEADERS = (
    "Recorded (UTC)", "Captured (UTC)", "Factory", "Product", "Product Name", "Batch", "Barcode", "Camera Score",
    "Camera Count", "Score Threshold", "Expected Count", "Profile Version", "Result", "Reasons", "Reject Request Status",
)
TRAILING_HEADERS_ALL = ("Fields (CAMERA / FIXED)", "Event ID")
TRAILING_HEADERS_BATCH = ("Other fields (CAMERA / FIXED)", "Event ID")

# Text Excel could start evaluating when a cell is edited, or treat specially.
_FORMULA_LIKE = re.compile(r"^[=+\-@\t\r\n]")
_ESCAPE_SEQUENCE = re.compile(r"_x[0-9A-Fa-f]{4}_")
# Characters XML 1.0 cannot carry, plus CR (an XML reader turns it into LF).
_NOT_XML_SAFE = re.compile(ILLEGAL_CHARACTERS_RE.pattern + r"|\r")

_REJECT_TEXT = {
    RejectState.PENDING: "PENDING",
    RejectState.DISPATCHING: "DISPATCHING",
    RejectState.DISPATCHED: "DISPATCHED (adapter acknowledged; not a confirmed physical rejection)",
    RejectState.DISPATCH_FAILED: "DISPATCH_FAILED",
    RejectState.UNCERTAIN: "UNCERTAIN",
}


class ExportTooLargeError(Exception):
    """The filters match more rows than an export may hold. No file is produced."""

    def __init__(self, count: int, limit: int) -> None:
        super().__init__(
            f"The filters match {count} recorded scans; an export holds at most {limit}. Narrow the filters."
        )
        self.count = count
        self.limit = limit


@dataclass(frozen=True)
class HistoryExport:
    """A finished export: the file (positioned at its start), its row count and its column set."""

    file: IO[bytes]
    rows: int
    columns: tuple[HistoryColumn, ...]
    column_set_version: int | None
    generated_at: datetime


def excel_text(value: str) -> str:
    """Text Excel will hold exactly: characters XML cannot carry become `_xHHHH_`, and a literal
    `_xHHHH_` in the data is escaped itself (`_x005F_xHHHH_`) so that it is not read as an escape."""
    escaped = _ESCAPE_SEQUENCE.sub(lambda m: "_x005F" + m.group(0), value)
    escaped = _NOT_XML_SAFE.sub(lambda m: f"_x{ord(m.group(0)):04X}_", escaped)
    if len(escaped) > EXCEL_CELL_MAX:
        raise StoredHistoryShapeError(f"a recorded value is longer than an Excel cell holds ({EXCEL_CELL_MAX} characters)")
    return escaped


def text_cell(sheet: WriteOnlyWorksheet, value: str) -> WriteOnlyCell:
    """A text cell: never a formula (openpyxl would make "=..." one), quote-prefixed when formula-like."""
    cell = WriteOnlyCell(sheet, value=excel_text(value))
    cell.data_type = "s"
    if _FORMULA_LIKE.match(value):
        cell.quotePrefix = True
    return cell


def number_cell(sheet: WriteOnlyWorksheet, value: int) -> WriteOnlyCell:
    return WriteOnlyCell(sheet, value=value)


def utc_text(moment: datetime) -> str:
    """P-22: UTC, `yyyy-MM-dd HH:mm:ss.fff` (milliseconds shown; the stored microseconds stay in the database)."""
    return moment.astimezone(UTC).strftime(TIME_FORMAT)[:-3]


def excel_time_text(moment: datetime) -> str:
    """The History Excel's time: `yyyy-MM-dd HH:mm:ss.fff` in EXCEL_ZONE."""
    return moment.astimezone(EXCEL_ZONE).strftime(TIME_FORMAT)[:-3]


def excel_headers(columns: tuple[HistoryColumn, ...], batch_view: bool, include_operator: bool = False) -> list[str]:
    headers = header_row(columns, batch_view, include_operator)
    headers[:2] = [f"Recorded ({EXCEL_ZONE_LABEL})", f"Captured ({EXCEL_ZONE_LABEL})"]
    return headers


def text_width(text: str) -> int:
    """Excel character units a text needs: wide (CJK) characters count twice."""
    return sum(2 if unicodedata.east_asian_width(ch) in ("W", "F") else 1 for ch in text)


class FittedSheet:
    """Writes rows to a write-only sheet with column widths that fit its content.

    Excel does not fit columns when a file opens, and a write-only sheet takes its widths before its first row: the
    first FIT_ROWS rows are held back, the widths are taken from the title and those rows (wide CJK characters count
    twice), and every later row is written straight away, so memory does not grow with the row count. The title row is
    bold and kept in view; close() puts filter buttons on it.
    """

    def __init__(self, sheet: WriteOnlyWorksheet, titles: list[str]) -> None:
        self.sheet = sheet
        self.titles = titles
        self.widths = [text_width(title) + 4 for title in titles]  # bold, and room for the filter button
        self.held: list[list[WriteOnlyCell]] = []
        self.rows = 0
        self.started = False

    def append(self, cells: list[WriteOnlyCell]) -> None:
        self.rows += 1
        if self.started:
            self.sheet.append(cells)
            return
        for index, cell in enumerate(cells):
            self.widths[index] = max(self.widths[index], text_width("" if cell.value is None else str(cell.value)) + 2)
        self.held.append(cells)
        if len(self.held) >= FIT_ROWS:
            self._start()

    def _start(self) -> None:
        for index, width in enumerate(self.widths, start=1):
            self.sheet.column_dimensions[get_column_letter(index)].width = min(FIT_MAX, max(FIT_MIN, width))
        self.sheet.freeze_panes = "A2"
        bold = Font(bold=True)
        title = [text_cell(self.sheet, text) for text in self.titles]
        for cell in title:
            cell.font = bold
        self.sheet.append(title)
        for cells in self.held:
            self.sheet.append(cells)
        self.held = []
        self.started = True

    def close(self) -> None:
        if not self.started:
            self._start()
        self.sheet.auto_filter.ref = f"A1:{get_column_letter(len(self.titles))}{self.rows + 1}"


def aggregate_text(scan: HistoryScan) -> str:
    """`CAMERA: a=1; b=2 | FIXED: c=3`, then the incomplete-traceability marker, as in the History view."""
    parts = []
    for source in history.SOURCES:
        values = [f"{f.name}={f.value}" for f in scan.other_fields if f.source == source]
        if values:
            parts.append(f"{source}: {'; '.join(values)}")
    text_value = " | ".join(parts)
    if scan.camera_field_issues:
        marker = f"Incomplete traceability: {len(scan.camera_field_issues)} issue(s)"
        text_value = f"{text_value} {marker}".strip()
    return text_value


def header_row(columns: tuple[HistoryColumn, ...], batch_view: bool, include_operator: bool = False) -> list[str]:
    dynamic = [f"{column.source}: {column.display_name}" for column in columns]
    return [*CORE_HEADERS, *(["Operator"] if include_operator else []), *dynamic, *(TRAILING_HEADERS_BATCH if batch_view else TRAILING_HEADERS_ALL)]


def core_values(scan: HistoryScan) -> dict[str, str | int]:
    values = (
        utc_text(scan.recorded_at), utc_text(scan.captured_at), scan.factory_code, scan.product_code,
        scan.product_name, scan.batch_code or "", scan.barcode, scan.camera_score, scan.camera_count,
        scan.score_threshold, scan.expected_camera_count, scan.profile_version_number, scan.result.value,
        "; ".join(reason.value for reason in scan.reasons),
        "" if scan.reject_request_state is None else _REJECT_TEXT[scan.reject_request_state], str(scan.source_event_id),
    )
    result = dict(zip((key for key in CORE_SOURCES if key != "operator"), values, strict=True))
    result["operator"] = scan.operator or ""
    # SAP columns for templates and automatic CSV exports. Empty without a scan-time SAP snapshot.
    result["sap_code"] = scan.sap_code or ""
    result["dn_number"] = scan.dn_number or ""
    result["customer"] = scan.customer or ""
    result["carton_extra"] = scan.carton_extra or ""
    return result


def row_values(scan: HistoryScan, include_operator: bool = False) -> list[str | int]:
    """Recorded History values in header order, shared by Excel and automatic CSV exports."""
    values = core_values(scan)
    cells = [values[key] for key in CORE_SOURCES if key not in ("operator", "event_id")]
    if include_operator:
        cells.append(scan.operator or MISSING)
    cells.extend(
        value.value if value.present and value.value is not None else MISSING
        for value in scan.column_values
    )
    cells.append(aggregate_text(scan))
    cells.append(values["event_id"])
    return cells


def scan_row(sheet: WriteOnlyWorksheet, scan: HistoryScan, include_operator: bool = False) -> list[WriteOnlyCell]:
    return [number_cell(sheet, value) if isinstance(value, int) else text_cell(sheet, value)
            for value in row_values(scan, include_operator)]


def _describe(filters: HistoryFilters) -> list[tuple[str, str]]:
    return [
        ("Batch filter", str(filters.batch_id) if filters.batch_id else "(any Batch)"),
        ("Product filter", str(filters.product_id) if filters.product_id else "(any Product)"),
        (f"Recorded from ({EXCEL_ZONE_LABEL})", excel_time_text(filters.recorded_from) if filters.recorded_from else "(none)"),
        (f"Recorded to ({EXCEL_ZONE_LABEL}, exclusive)", excel_time_text(filters.recorded_to) if filters.recorded_to else "(none)"),
        ("Barcode (exact)", filters.barcode if filters.barcode is not None else "(none)"),
        ("Result", filters.result.value if filters.result else "(any)"),
        ("Reason", filters.reason.value if filters.reason else "(any)"),
    ]


def export_history(database: Database, filters: HistoryFilters, *, limit: int = EXPORT_ROW_LIMIT) -> HistoryExport:
    """Writes the recorded scans matching `filters` to a temporary .xlsx file. Read only.

    One REPEATABLE READ, READ ONLY transaction: the count, the pinned columns and the rows come
    from one snapshot. Over `limit` rows: ExportTooLargeError, before anything is written.
    """
    filters.validate()
    generated_at = datetime.now(UTC)
    workbook = Workbook(write_only=True)
    sheet = workbook.create_sheet("History")
    about = workbook.create_sheet("Export")
    rows = 0
    with database.session() as session:
        session.connection(execution_options={"isolation_level": "REPEATABLE READ"})
        session.execute(text("SET TRANSACTION READ ONLY"))
        include_operator = EXCEL_OPERATOR_COLUMN and _include_operator(session, filters)
        if filters.product_id is not None and session.get(Product, filters.product_id) is None:
            raise ProductNotFoundError()
        columns: tuple[HistoryColumn, ...] = ()
        pin: int | None = None
        if filters.batch_id is not None:
            if session.get(Batch, filters.batch_id) is None:
                raise BatchNotFoundError()
            pin = session.execute(
                select(func.max(BatchFieldCatalog.ordinal)).where(BatchFieldCatalog.batch_id == filters.batch_id)
            ).scalar_one()
            columns = history._columns(session, filters.batch_id, pin)

        query = history._query(filters)
        count = session.execute(select(func.count()).select_from(query.order_by(None).subquery())).scalar_one()
        if count > limit:
            raise ExportTooLargeError(count, limit)

        headers = excel_headers(columns, filters.batch_id is not None, include_operator)
        # Readable when opened: fitted widths, the title row bold and kept in view, filter buttons on it.
        fitted = FittedSheet(sheet, headers)
        result = session.execute(query.execution_options(stream_results=True, yield_per=FETCH_SIZE))
        for row in result:
            rows += 1
            if rows > limit:  # cannot happen within one snapshot; never write a partial file regardless
                raise ExportTooLargeError(rows, limit)
            scan = history._scan(row, columns)
            cells = scan_row(sheet, scan, include_operator)
            cells[:2] = [text_cell(sheet, excel_time_text(scan.recorded_at)), text_cell(sheet, excel_time_text(scan.captured_at))]
            fitted.append(cells)
        fitted.close()

    about.column_dimensions["A"].width = 30
    about.column_dimensions["B"].width = 60
    about.append([text_cell(about, "Smart Track V2 History export"), text_cell(about, "")])
    about.append([text_cell(about, f"Generated ({EXCEL_ZONE_LABEL})"), text_cell(about, excel_time_text(generated_at))])
    about.append([text_cell(about, "Times"), text_cell(about, f"Singapore time ({EXCEL_ZONE_LABEL})")])
    about.append([text_cell(about, "Rows"), number_cell(about, rows)])
    about.append([text_cell(about, "Row limit"), number_cell(about, limit)])
    about.append([
        text_cell(about, "Pinned field columns"),
        text_cell(about, "(no Batch filter: values in Fields)" if filters.batch_id is None
                  else f"{len(columns)} column(s) up to catalogue entry {pin}"),
    ])
    for name, value in _describe(filters):
        about.append([text_cell(about, name), text_cell(about, value)])
    about.append([
        text_cell(about, "Note"),
        text_cell(about, "Only scans recorded with History ON are listed. Values are as recorded with each scan."),
    ])

    target = tempfile.SpooledTemporaryFile(max_size=8 * 1024 * 1024)
    workbook.save(target)
    target.seek(0)
    return HistoryExport(file=target, rows=rows, columns=columns, column_set_version=pin, generated_at=generated_at)


def _include_operator(session, filters: HistoryFilters) -> bool:
    query = select(Factory.id).where(Factory.record_operator.is_(True))
    if filters.factory_id is not None:
        query = query.where(Factory.id == filters.factory_id)
    return session.execute(query.limit(1)).first() is not None

