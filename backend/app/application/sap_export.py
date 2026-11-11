"""Automatic History export into the customer's `outgoing` folder (Leschaco: Seeburger collects it by SFTP).

The backend writes the folder directly; there is no SFTP client. Folders and the template are set by the
management command `sap-export` only. By default, CSV columns follow History with the scan-time
SAP, DN, Customer and Carton extra snapshot, and times use the configured local offset (UTC+8 by
default). An explicitly selected CSV template supplies its own columns and time offset instead.

When:
- mode UNLOCK (default): the client queues its Batch when it unlocks it; one file per Batch.
- mode INTERVAL: every N minutes, the scans recorded since the last export, one file per Batch.

Every exported History row is remembered (`sap_exported_scans`). A file is
written in the staging folder, recorded as STAGED together with its rows, moved into `outgoing` whole
(same drive: one rename), then marked DELIVERED. A round first settles STAGED files left by a failure
or a restart: moved if the staged file is still there, otherwise treated as DELIVERED, whether or not
it remains in `outgoing`. This prevents re-export after Seeburger has collected a file. The staging
folder must not be changed manually: deleting a staged file can cause those rows to be lost from export.

An export failure never affects production: it is a fixed error code in `sap_export_settings.last_error`,
an audit event, and is tried again at the next round. Smart Track never deletes files in `outgoing`.
"""

import csv
import io
import logging
import os
import re
import uuid
from datetime import UTC, datetime, timedelta, timezone
from pathlib import Path
from typing import Any

from sqlalchemy import and_, delete, exists, func, select, text

from app.application import history, history_export
from app.application.accounts import record_audit
from app.application.product_configuration import FactoryNotFoundError
from app.application.template_export import csv_text, values, zone_text
from app.application.history_export import EXPORT_ROW_LIMIT, ExportTooLargeError
from app.domain.export_templates import SAP_SOURCES, validate_utc_offset_minutes
from app.domain.product_configuration import InvalidConfigurationValueError
from app.infrastructure.database import Database
from app.infrastructure.models import (
    Batch,
    BatchFieldCatalog,
    EventReceipt,
    ExportTemplate,
    Factory,
    SapExportedScan,
    SapExportFile,
    SapExportRequest,
    SapExportSettings,
)

logger = logging.getLogger("smarttrack.sap_export")

_UNSAFE = re.compile(r"[^A-Za-z0-9._-]")
NO_BATCH = "NOBATCH"


class SapExportError(Exception):
    """A refused management or API request. The message is fixed text and safe to show."""

    def __init__(self, code: str, message: str, status: int = 422) -> None:
        self.code = code
        self.status = status
        super().__init__(message)


# --- settings (management command) -----------------------------------------------------------


def _folder(value: str, name: str, *, create: bool = False) -> str:
    path = Path(value)
    if not path.is_absolute():
        raise SapExportError("folder_not_absolute", f"the {name} folder must be an absolute path")
    if create:
        path.mkdir(parents=True, exist_ok=True)
    if not path.is_dir():
        raise SapExportError("folder_missing", f"the {name} folder does not exist")
    return str(path.resolve())


def configure(database: Database, factory_code: str, outgoing: str, staging: str, template_name: str | None = None,
              every_minutes: int | None = None, *, utc_offset_minutes: int = 480) -> SapExportSettings:
    """Set a Factory's export and turn it on. `staging` is created when missing and must be on the
    same drive as `outgoing`, so a finished file arrives there in one rename."""
    outgoing_path = _folder(outgoing, "outgoing")
    staging_path = _folder(staging, "staging", create=True)
    if os.path.splitdrive(outgoing_path)[0].lower() != os.path.splitdrive(staging_path)[0].lower():
        raise SapExportError("staging_other_drive", "the staging folder must be on the same drive as the outgoing folder")
    if os.path.normcase(outgoing_path) == os.path.normcase(staging_path):
        raise SapExportError("folders_not_distinct", "the staging folder must not be the outgoing folder")
    if every_minutes is not None and not 1 <= every_minutes <= 1440:
        raise SapExportError("invalid_interval", "--every-minutes must be 1 to 1440")
    if template_name is None:
        try:
            validate_utc_offset_minutes(utc_offset_minutes)
        except InvalidConfigurationValueError:
            raise SapExportError("invalid_utc_offset", "--utc-offset-minutes must be -720 to 840, in multiples of 15") from None
    with database.transaction() as session:
        factory = session.scalar(select(Factory).where(Factory.code == factory_code))
        if factory is None:
            raise SapExportError("factory_not_found", "Factory not found", 404)
        template = None
        if template_name is not None:
            template = session.scalar(select(ExportTemplate).where(
                ExportTemplate.factory_id == factory.id, ExportTemplate.name == template_name))
            if template is None:
                raise SapExportError("template_not_found", "no export template of this name in the Factory")
            if template.file_format != "csv":
                raise SapExportError("template_not_csv", "the export template must have the CSV file format")
        row = session.get(SapExportSettings, factory.id, with_for_update=True)
        if row is None:
            row = SapExportSettings(factory_id=factory.id)
            session.add(row)
        row.enabled = True
        row.outgoing_folder, row.staging_folder = outgoing_path, staging_path
        row.template_id = template.id if template else None
        row.columns_from = "template" if template else "history"
        row.utc_offset_minutes = template.utc_offset_minutes if template else utc_offset_minutes
        row.mode, row.interval_minutes = ("INTERVAL", every_minutes) if every_minutes else ("UNLOCK", None)
        row.last_error = None
        row.updated_at = datetime.now(UTC)
        session.flush()
        session.expunge(row)
    return row


def disable(database: Database, factory_code: str) -> None:
    """Turn a Factory's export off; the settings and the export record are kept."""
    with database.transaction() as session:
        factory = session.scalar(select(Factory).where(Factory.code == factory_code))
        if factory is None:
            raise SapExportError("factory_not_found", "Factory not found", 404)
        row = session.get(SapExportSettings, factory.id, with_for_update=True)
        if row is None:
            raise SapExportError("not_configured", "the export of this Factory was never set up")
        row.enabled = False
        row.updated_at = datetime.now(UTC)


def _state(session, factory_id: uuid.UUID, settings: SapExportSettings | None) -> dict[str, Any]:  # type: ignore[no-untyped-def]
    template = session.get(ExportTemplate, settings.template_id) if settings and settings.template_id else None
    pending = session.scalar(select(func.count()).select_from(SapExportRequest)
                             .where(SapExportRequest.factory_id == factory_id)) or 0
    return {
        "configured": settings is not None,
        "enabled": bool(settings and settings.enabled),
        "mode": settings.mode if settings else None,
        "interval_minutes": settings.interval_minutes if settings else None,
        "template": template.name if template else None,
        "columns_from": settings.columns_from if settings else None,
        "utc_offset_minutes": (template.utc_offset_minutes if template else settings.utc_offset_minutes) if settings else None,
        "last_run_at": settings.last_run_at if settings else None,
        "last_success_at": settings.last_success_at if settings else None,
        "last_error": settings.last_error if settings else None,
        "last_file": settings.last_file if settings else None,
        "pending_batches": pending,
    }


def management_status(database: Database) -> list[dict[str, Any]]:
    """Every Factory's export settings and state, with the folder paths (management output only)."""
    with database.session() as session:
        rows = session.execute(select(Factory, SapExportSettings)
                               .outerjoin(SapExportSettings, SapExportSettings.factory_id == Factory.id)
                               .order_by(Factory.code)).all()
        return [{"factory_code": factory.code, "outgoing_folder": settings.outgoing_folder if settings else None,
                 "staging_folder": settings.staging_folder if settings else None,
                 **_state(session, factory.id, settings)} for factory, settings in rows]


def status(database: Database, factory_id: uuid.UUID) -> dict[str, Any]:
    """The export state of one Factory for the client (Console notice, Diagnostics). No folder paths."""
    with database.session() as session:
        if session.get(Factory, factory_id) is None:
            raise FactoryNotFoundError()
        return _state(session, factory_id, session.get(SapExportSettings, factory_id))


def request_batch(database: Database, factory_id: uuid.UUID, batch_id: uuid.UUID) -> bool:
    """Queue a Batch the client has just unlocked. Returns False (nothing queued) when the Factory's export
    is off or not in mode UNLOCK. Never blocks on the export itself."""
    with database.transaction() as session:
        batch = session.get(Batch, batch_id)
        if batch is None or batch.factory_id != factory_id:
            raise SapExportError("batch_not_found", "The batch does not exist.", 404)
        settings = session.get(SapExportSettings, factory_id)
        if settings is None or not settings.enabled or settings.mode != "UNLOCK":
            return False
        already = session.scalar(select(SapExportRequest.id).where(
            SapExportRequest.factory_id == factory_id, SapExportRequest.batch_id == batch_id))
        if already is None:
            session.add(SapExportRequest(factory_id=factory_id, batch_id=batch_id))
        return True


# --- the export round ------------------------------------------------------------------------


def _safe(value: str) -> str:
    return _UNSAFE.sub("_", value)[:60] or "_"


def _file_name(session, settings: SapExportSettings, factory: Factory, batch_code: str | None,  # type: ignore[no-untyped-def]
               now: datetime, offset: int) -> str:
    local = now.astimezone(timezone(timedelta(minutes=offset)))
    base = f"SmartTrack_{_safe(factory.code)}_{_safe(batch_code) if batch_code else NO_BATCH}_{local:%Y%m%d-%H%M%S}"
    for counter in range(1000):
        name = f"{base}.csv" if counter == 0 else f"{base}-{counter}.csv"
        taken = session.scalar(select(SapExportFile.id).where(
            SapExportFile.factory_id == factory.id, SapExportFile.file_name == name))
        if taken is None and not os.path.lexists(os.path.join(settings.outgoing_folder, name)) \
                and not os.path.lexists(os.path.join(settings.staging_folder, name)):
            return name
    raise FileExistsError(base)


def _unexported(factory_id: uuid.UUID, batch_id: uuid.UUID | None, *, any_batch: bool):  # type: ignore[no-untyped-def]
    query = history._query(history.HistoryFilters(factory_id=factory_id, batch_id=batch_id))
    query = query.where(~exists().where(SapExportedScan.source_event_id == EventReceipt.source_event_id))
    if not any_batch and batch_id is None:
        query = query.where(EventReceipt.batch_id.is_(None))
    return query.order_by(None).order_by(EventReceipt.created_at, EventReceipt.source_event_id).limit(EXPORT_ROW_LIMIT + 1)


def _export_group(database: Database, settings: SapExportSettings, factory: Factory, template: ExportTemplate | None,
                  batch_id: uuid.UUID | None, batch_code: str | None, now: datetime) -> str | None:
    """Export the unexported rows of one Batch (or of no Batch) into one file. Returns its name, or None."""
    with database.session() as session:
        session.connection(execution_options={"isolation_level": "REPEATABLE READ"})
        session.execute(text("SET TRANSACTION READ ONLY"))
        columns = ()
        include_operator = False
        offset = template.utc_offset_minutes if template else settings.utc_offset_minutes
        if template is None:
            if batch_id is not None:
                pin = session.scalar(select(func.max(BatchFieldCatalog.ordinal))
                                     .where(BatchFieldCatalog.batch_id == batch_id))
                columns = history._columns(session, batch_id, pin)
            include_operator = history_export._include_operator(session, history.HistoryFilters(factory_id=factory.id))
        rows = session.execute(_unexported(factory.id, batch_id, any_batch=False)).all()
        if not rows:
            return None
        if len(rows) > EXPORT_ROW_LIMIT:
            raise ExportTooLargeError(len(rows), EXPORT_ROW_LIMIT)
        name = _file_name(session, settings, factory, batch_code, now, offset)
    buffer = io.StringIO(newline="")
    writer = csv.writer(buffer, quoting=csv.QUOTE_ALL, lineterminator="\r\n")
    sap_index = len(history_export.CORE_HEADERS) + int(include_operator)
    if template is not None:
        headers = [column["header"] for column in template.columns]
    else:
        headers = history_export.header_row(columns, batch_id is not None, include_operator)
        zone_label = zone_text(offset) if offset else "UTC"
        headers[:2] = [f"Recorded ({zone_label})", f"Captured ({zone_label})"]
        headers[sap_index:sap_index] = ["SAP", "DN", "Customer", "Carton extra"]
    writer.writerow([csv_text(header) for header in headers])
    identifiers = []
    for row in rows:
        scan = history._scan(row, columns)
        if template is not None:
            cells = values(scan, template.columns, offset)
        else:
            cells = history_export.row_values(scan, include_operator)
            try:
                zone = timezone(timedelta(minutes=offset))
                cells[:2] = [moment.astimezone(zone).strftime(history_export.TIME_FORMAT)[:-3]
                             for moment in (scan.recorded_at, scan.captured_at)]
            except OverflowError:
                raise history.StoredHistoryShapeError("a recorded time is outside the export time zone range") from None
            core = history_export.core_values(scan)
            cells[sap_index:sap_index] = [core[key] for key in SAP_SOURCES]
        writer.writerow([csv_text(value) for value in cells])
        identifiers.append(scan.source_event_id)
    staged = os.path.join(settings.staging_folder, name)
    with open(staged, "x", encoding="utf-8-sig", newline="") as handle:
        handle.write(buffer.getvalue())
        handle.flush()
        os.fsync(handle.fileno())
    file_id = uuid.uuid4()
    try:
        with database.transaction() as session:
            session.add(SapExportFile(id=file_id, factory_id=factory.id, file_name=name, rows=len(identifiers),
                                      state="STAGED"))
            session.flush()
            session.add_all(SapExportedScan(source_event_id=identifier, file_id=file_id) for identifier in identifiers)
    except BaseException:
        os.remove(staged)  # not recorded: the rows stay unexported
        raise
    _deliver(database, settings, file_id, name)
    return name


def _deliver(database: Database, settings: SapExportSettings, file_id: uuid.UUID, name: str) -> None:
    """Move a STAGED file into `outgoing` (never overwriting) and mark it DELIVERED."""
    staged = os.path.join(settings.staging_folder, name)
    target = os.path.join(settings.outgoing_folder, name)
    if os.path.lexists(staged):
        os.rename(staged, target)  # Windows: refuses an existing target
    with database.transaction() as session:
        record = session.get(SapExportFile, file_id, with_for_update=True)
        record.state, record.delivered_at = "DELIVERED", datetime.now(UTC)


def _settle_staged(database: Database, settings: SapExportSettings) -> list[str]:
    delivered = []
    with database.session() as session:
        staged = session.execute(select(SapExportFile.id, SapExportFile.file_name).where(
            SapExportFile.factory_id == settings.factory_id, SapExportFile.state == "STAGED")).all()
    for file_id, name in staged:
        if os.path.lexists(os.path.join(settings.staging_folder, name)):
            _deliver(database, settings, file_id, name)
        else:
            with database.transaction() as session:
                record = session.get(SapExportFile, file_id, with_for_update=True)
                record.state, record.delivered_at = "DELIVERED", datetime.now(UTC)
            logger.warning("Staged SAP export file is no longer in staging; treated as delivered",
                           extra={"fields": {"file": name}})
        delivered.append(name)
    return delivered


def _groups(database: Database, settings: SapExportSettings, now: datetime) -> list[tuple[int | None, uuid.UUID | None, str | None]]:
    """(request id or None, batch id, batch code) to export in this round."""
    with database.session() as session:
        if settings.mode == "UNLOCK":
            return [(request_id, batch_id, code) for request_id, batch_id, code in session.execute(
                select(SapExportRequest.id, SapExportRequest.batch_id, Batch.code)
                .join(Batch, Batch.id == SapExportRequest.batch_id)
                .where(SapExportRequest.factory_id == settings.factory_id).order_by(SapExportRequest.id))]
        due = settings.last_success_at is None or \
            now - settings.last_success_at >= timedelta(minutes=settings.interval_minutes or 1)
        if not due:
            return []
        query = history._query(history.HistoryFilters(factory_id=settings.factory_id)).where(
            ~exists().where(SapExportedScan.source_event_id == EventReceipt.source_event_id))
        batch_ids = {row.batch_id for row in session.execute(query.order_by(None))}
        codes = dict(session.execute(select(Batch.id, Batch.code).where(Batch.id.in_([b for b in batch_ids if b]))).all())
        return [(None, batch_id, codes.get(batch_id) if batch_id else None)
                for batch_id in sorted(batch_ids, key=lambda b: (b is None, codes.get(b, "")))]


def _run_factory(database: Database, settings: SapExportSettings, now: datetime) -> None:
    problem: str | None = None
    written: list[str] = []
    with database.session() as session:
        factory = session.get(Factory, settings.factory_id)
        template = (session.get(ExportTemplate, settings.template_id)
                    if settings.columns_from == "template" and settings.template_id else None)
        if template is not None:
            session.expunge(template)
        session.expunge(factory)
    if not os.path.isdir(settings.outgoing_folder) or not os.path.isdir(settings.staging_folder):
        problem = "folder_unavailable"
    elif settings.columns_from == "template" and template is None:
        problem = "template_missing"
    elif settings.columns_from == "template" and template.file_format != "csv":
        problem = "template_not_csv"
    else:
        try:
            written.extend(_settle_staged(database, settings))
            for request_id, batch_id, batch_code in _groups(database, settings, now):
                name = _export_group(database, settings, factory, template, batch_id, batch_code, now)
                if name is not None:
                    written.append(name)
                if request_id is not None:
                    with database.transaction() as session:
                        session.execute(delete(SapExportRequest).where(SapExportRequest.id == request_id))
        except OSError:
            problem = "write_failed"
        except history.StoredHistoryShapeError:
            problem = "stored_value_not_exportable"
        except ExportTooLargeError:
            problem = "export_too_large"
    with database.transaction() as session:
        row = session.get(SapExportSettings, settings.factory_id, with_for_update=True)
        if row is None:
            return
        row.last_run_at = now
        if written:
            row.last_file = written[-1]
        if problem is None:
            if written or settings.mode == "INTERVAL" and (row.last_success_at is None or now - row.last_success_at
                                                          >= timedelta(minutes=row.interval_minutes or 1)):
                row.last_success_at = now
            row.last_error = None
        else:
            if row.last_error != problem:
                record_audit(session, "sap_export_failed", factory_id=settings.factory_id, details={"error": problem})
            row.last_error = problem
        for name in written:
            record_audit(session, "sap_export_written", factory_id=settings.factory_id, details={"file": name})
    for name in written:
        logger.info("SAP export file written", extra={"fields": {"operation": "sap_export", "file": name}})
    if problem is not None:
        logger.warning("SAP export failed", extra={"fields": {"operation": "sap_export", "error_code": problem}})


def run_once(database: Database, now: datetime | None = None) -> None:
    """One round over every enabled Factory. A Factory's failure never stops the others."""
    now = now or datetime.now(UTC)
    with database.session() as session:
        rows = session.scalars(select(SapExportSettings).where(SapExportSettings.enabled.is_(True))).all()
        for row in rows:
            session.expunge(row)
    for row in rows:
        try:
            _run_factory(database, row, now)
        except Exception as exc:  # noqa: BLE001 - the export must never stop the server
            logger.warning("SAP export round failed", extra={"fields": {
                "operation": "sap_export", "error_type": type(exc).__name__}})


def forget_factory(session, factory_id: uuid.UUID, events) -> dict[str, int]:  # type: ignore[no-untyped-def]
    """For clearing production data: the export record of these scans, and the Factory's queued Batches."""
    deleted = {
        "sap_exported_scans": session.execute(delete(SapExportedScan).where(
            SapExportedScan.source_event_id.in_(events)).execution_options(synchronize_session=False)).rowcount or 0,
        "sap_export_requests": session.execute(delete(SapExportRequest).where(
            SapExportRequest.factory_id == factory_id).execution_options(synchronize_session=False)).rowcount or 0,
    }
    session.execute(delete(SapExportFile).where(and_(
        SapExportFile.factory_id == factory_id,
        ~exists().where(SapExportedScan.file_id == SapExportFile.id))).execution_options(synchronize_session=False))
    return deleted
