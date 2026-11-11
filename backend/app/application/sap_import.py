"""SAP -> DN mappings: the picklist folder import, its settings and the mapping queries.

The customer's EDI system uploads picklist CSV files over SFTP into a folder on this PC. The backend
reads that folder directly: there is no SFTP client and no SFTP password here. Folder paths are set by
the management command only (`sap-import`); no API route can set or change them.

The importer never lets an error escape into the server: every failure becomes a fixed error code in
`sap_import_settings.last_error` and a log line without file content (customer names are business
data), and is tried again on the next round.
"""

import logging
import os
import shutil
import threading
import uuid
from dataclasses import dataclass, field
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

from sqlalchemy import func, or_, select
from sqlalchemy.dialects.postgresql import insert

from app.application.accounts import record_audit
from app.application.product_configuration import FactoryNotFoundError
from app.domain.sap_mapping import (
    CUSTOMER_MAX_LENGTH,
    DN_MAX_LENGTH,
    MAX_FILE_BYTES,
    MappingRow,
    PicklistError,
    clean_text,
    is_sap_code,
    parse_picklist,
)
from app.infrastructure.database import Database
from app.infrastructure.models import AuditEvent, Factory, SapImportSettings, SapMapping

logger = logging.getLogger("smarttrack.sap_import")

POLL_SECONDS = 60.0
_FILE_NAME_MAX = 255


class SapImportError(Exception):
    """A refused management or API request. The message is fixed text and safe to show."""

    def __init__(self, code: str, message: str, status: int = 422) -> None:
        self.code = code
        self.status = status
        super().__init__(message)


# --- settings (management command) -----------------------------------------------------------


def _factory_by_code(session, factory_code: str) -> Factory:  # type: ignore[no-untyped-def]
    factory = session.scalar(select(Factory).where(Factory.code == factory_code))
    if factory is None:
        raise SapImportError("factory_not_found", "Factory not found", 404)
    return factory


def _existing_folder(value: str, name: str) -> str:
    path = Path(value)
    if not path.is_absolute():
        raise SapImportError("folder_not_absolute", f"the {name} folder must be an absolute path")
    if not path.is_dir():
        raise SapImportError("folder_missing", f"the {name} folder does not exist (it is not created automatically)")
    return str(path.resolve())


def configure(database: Database, factory_code: str, incoming: str,
              processed: str | None = None, failed: str | None = None) -> SapImportSettings:
    """Set a Factory's three folders and turn the import on.

    `processed` and `failed` default to the folders of those names next to `incoming`. All three must
    already exist and be different folders.
    """
    incoming_path = _existing_folder(incoming, "incoming")
    parent = Path(incoming_path).parent
    processed_path = _existing_folder(processed or str(parent / "processed"), "processed")
    failed_path = _existing_folder(failed or str(parent / "failed"), "failed")
    if len({os.path.normcase(p) for p in (incoming_path, processed_path, failed_path)}) != 3:
        raise SapImportError("folders_not_distinct", "the incoming, processed and failed folders must be different")
    with database.transaction() as session:
        factory = _factory_by_code(session, factory_code)
        row = session.get(SapImportSettings, factory.id, with_for_update=True)
        if row is None:
            row = SapImportSettings(factory_id=factory.id)
            session.add(row)
        row.enabled = True
        row.incoming_folder, row.processed_folder, row.failed_folder = incoming_path, processed_path, failed_path
        row.last_error = None
        row.updated_at = datetime.now(UTC)
        session.flush()
        session.expunge(row)
    return row


def disable(database: Database, factory_code: str) -> None:
    """Turn a Factory's import off; the folders are kept."""
    with database.transaction() as session:
        factory = _factory_by_code(session, factory_code)
        row = session.get(SapImportSettings, factory.id, with_for_update=True)
        if row is None:
            raise SapImportError("not_configured", "the SAP import of this Factory was never set up")
        row.enabled = False
        row.updated_at = datetime.now(UTC)


def management_status(database: Database) -> list[dict[str, Any]]:
    """Every Factory's import settings and state, with the folder paths (management output only)."""
    with database.session() as session:
        counts = dict(session.execute(
            select(SapMapping.factory_id, func.count()).group_by(SapMapping.factory_id)).all())
        rows = session.execute(
            select(Factory, SapImportSettings).outerjoin(SapImportSettings, SapImportSettings.factory_id == Factory.id)
            .order_by(Factory.code)).all()
        return [{
            "factory_code": factory.code,
            "configured": settings is not None,
            "enabled": bool(settings and settings.enabled),
            "incoming_folder": settings.incoming_folder if settings else None,
            "processed_folder": settings.processed_folder if settings else None,
            "failed_folder": settings.failed_folder if settings else None,
            "last_poll_at": settings.last_poll_at if settings else None,
            "last_success_at": settings.last_success_at if settings else None,
            "last_error": settings.last_error if settings else None,
            "last_file": settings.last_file if settings else None,
            "mappings": counts.get(factory.id, 0),
        } for factory, settings in rows]


def status(database: Database, factory_id: uuid.UUID) -> dict[str, Any]:
    """The import state of one Factory for the client. Folder paths are never returned."""
    with database.session() as session:
        if session.get(Factory, factory_id) is None:
            raise FactoryNotFoundError()
        settings = session.get(SapImportSettings, factory_id)
        mappings = session.scalar(select(func.count()).select_from(SapMapping).where(SapMapping.factory_id == factory_id))
        return {
            "configured": settings is not None,
            "enabled": bool(settings and settings.enabled),
            "last_poll_at": settings.last_poll_at if settings else None,
            "last_success_at": settings.last_success_at if settings else None,
            "last_error": settings.last_error if settings else None,
            "last_file": settings.last_file if settings else None,
            "mappings": mappings or 0,
        }


# --- queries and manual changes --------------------------------------------------------------


def _view(row: SapMapping) -> dict[str, Any]:
    return {"sap_code": row.sap_code, "dn_number": row.dn_number, "customer": row.customer,
            "source": row.source, "source_file": row.source_file, "updated_at": row.updated_at}


def _ascii_lower(value: str) -> str:
    return "".join(chr(ord(c) + 32) if "A" <= c <= "Z" else c for c in value)


def list_mappings(database: Database, factory_id: uuid.UUID, q: str | None, limit: int, offset: int) -> dict[str, Any]:
    """One page of a Factory's mappings by SAP code. `q` matches a SAP prefix, or part of a DN or customer."""
    with database.session() as session:
        if session.get(Factory, factory_id) is None:
            raise FactoryNotFoundError()
        query = select(SapMapping).where(SapMapping.factory_id == factory_id)
        text = (q or "").strip()
        if text:
            # Case-insensitive for ASCII letters only, independent of the database locale (COLLATE "C").
            needle = _ascii_lower(text)
            query = query.where(or_(SapMapping.sap_code.startswith(text, autoescape=True),
                                    func.lower(SapMapping.dn_number.collate("C")).contains(needle, autoescape=True),
                                    func.lower(SapMapping.customer.collate("C")).contains(needle, autoescape=True)))
        total = session.scalar(select(func.count()).select_from(query.subquery()))
        rows = session.scalars(query.order_by(SapMapping.sap_code).limit(limit).offset(offset)).all()
        return {"items": [_view(row) for row in rows], "total": total or 0}


def lookup(database: Database, factory_id: uuid.UUID, sap_code: str) -> dict[str, Any] | None:
    """The mapping of one SAP code, or None."""
    if not is_sap_code(sap_code):
        return None
    with database.session() as session:
        row = session.get(SapMapping, (factory_id, sap_code))
        return _view(row) if row is not None else None


def save_manual(database: Database, factory_id: uuid.UUID, sap_code: str, dn_number: str, customer: str, *,
                actor: Any = None, station: Any = None) -> dict[str, Any]:
    """Create or change one mapping by hand; audited with the old and new values' codes only."""
    if not is_sap_code(sap_code):
        raise SapImportError("invalid_sap_code", "The SAP code must be six digits.")
    dn = clean_text(dn_number, DN_MAX_LENGTH)
    name = clean_text(customer, CUSTOMER_MAX_LENGTH)
    if dn is None or name is None:
        raise SapImportError("invalid_mapping", "DN must be 1-64 and customer 1-200 characters, without control characters.")
    with database.transaction() as session:
        if session.get(Factory, factory_id) is None:
            raise FactoryNotFoundError()
        row = session.get(SapMapping, (factory_id, sap_code), with_for_update=True)
        created = row is None
        previous_dn = None if created else row.dn_number
        if created:
            row = SapMapping(factory_id=factory_id, sap_code=sap_code)
            session.add(row)
        row.dn_number, row.customer, row.source, row.source_file = dn, name, "MANUAL", None
        row.updated_at = datetime.now(UTC)
        record_audit(session, "sap_mapping_changed", actor=actor, station=station, factory_id=factory_id,
                     details={"sap_code": sap_code, "created": created, "previous_dn_number": previous_dn,
                              "dn_number": dn})
        session.flush()
        return _view(row)


def delete_manual(database: Database, factory_id: uuid.UUID, sap_code: str, *, actor: Any = None,
                  station: Any = None) -> None:
    """Remove one mapping by hand; audited."""
    with database.transaction() as session:
        if session.get(Factory, factory_id) is None:
            raise FactoryNotFoundError()
        row = session.get(SapMapping, (factory_id, sap_code), with_for_update=True) if is_sap_code(sap_code) else None
        if row is None:
            raise SapImportError("mapping_not_found", "The SAP code has no mapping.", 404)
        record_audit(session, "sap_mapping_deleted", actor=actor, station=station, factory_id=factory_id,
                     details={"sap_code": sap_code, "dn_number": row.dn_number})
        session.delete(row)


# --- the folder import -----------------------------------------------------------------------


Signature = tuple[int, int]  # size, modification time in ns


@dataclass
class ImportState:
    """What the importer remembers between rounds.

    - `seen`: the size and modification time of each file at the previous round. A file is read only
      when it is unchanged over two consecutive rounds (so a file still being uploaded is never read).
      After a restart every file waits one extra round.
    - `pending_moves`: files already imported or refused whose move failed (for example, held open by
      another program). Only the move is retried: they are not read or audited again. After a restart,
      the committed audit record recovers this state by file name, size and modification time.
    """

    seen: dict[str, Signature] = field(default_factory=dict)
    pending_moves: dict[str, tuple[Signature, str, str | None]] = field(default_factory=dict)


def _signature(path: str) -> Signature:
    stat = os.stat(path)
    return stat.st_size, stat.st_mtime_ns


def _free_name(folder: str, name: str, now: datetime) -> str:
    target = os.path.join(folder, name)
    if not os.path.lexists(target):
        return target
    stem, suffix = os.path.splitext(name)
    stamp = now.strftime("%Y%m%dT%H%M%SZ")
    for counter in range(1000):
        candidate = f"{stem}-{stamp}{suffix}" if counter == 0 else f"{stem}-{stamp}-{counter}{suffix}"
        target = os.path.join(folder, candidate)
        if not os.path.lexists(target):
            return target
    raise FileExistsError(name)


def _move(source: str, folder: str, now: datetime) -> str:
    """Move a file into `folder` without overwriting anything there; returns the new path."""
    target = _free_name(folder, os.path.basename(source), now)
    try:
        os.rename(source, target)  # Windows: refuses an existing target, never replaces it
    except OSError as exc:
        if getattr(exc, "errno", None) != 18:  # EXDEV: another volume
            raise
        shutil.move(source, target)
    return target


def _write_error_note(moved_to: str, code: str, line: int | None) -> None:
    note = f"error: {code}\n" + (f"line: {line}\n" if line is not None else "")
    with open(moved_to + ".error.txt", "x", encoding="utf-8", newline="\n") as handle:
        handle.write(note)


def _read_limited(path: str) -> bytes:
    with open(path, "rb") as handle:
        return handle.read(MAX_FILE_BYTES + 1)


def _import_rows(database: Database, factory_id: uuid.UUID, name: str, rows: list[MappingRow], now: datetime,
                 signature: Signature) -> None:
    with database.transaction() as session:
        statement = insert(SapMapping).values([
            {"factory_id": factory_id, "sap_code": row.sap_code, "dn_number": row.dn_number,
             "customer": row.customer, "source": "IMPORT", "source_file": name, "updated_at": now}
            for row in rows])
        excluded = statement.excluded
        session.execute(statement.on_conflict_do_update(
            index_elements=[SapMapping.factory_id, SapMapping.sap_code],
            set_={"dn_number": excluded.dn_number, "customer": excluded.customer, "source": excluded.source,
                  "source_file": excluded.source_file, "updated_at": excluded.updated_at}))
        record_audit(session, "sap_mappings_imported", factory_id=factory_id,
                     details={"file": name, "rows": len(rows), "file_size": signature[0], "file_mtime_ns": signature[1]})


def _record_rejection(database: Database, factory_id: uuid.UUID, name: str, error: PicklistError,
                      signature: Signature) -> None:
    with database.transaction() as session:
        record_audit(session, "sap_mappings_rejected", factory_id=factory_id,
                     details={"file": name, "error": error.code, "line": error.line,
                              "file_size": signature[0], "file_mtime_ns": signature[1]})


def _completed_file(database: Database, factory_id: uuid.UUID, name: str, signature: Signature,
                    settings: SapImportSettings) -> tuple[Signature, str, str | None] | None:
    """Recover a committed import's pending move after a server restart, using its audit record."""
    with database.session() as session:
        event = session.scalar(select(AuditEvent).where(
            AuditEvent.factory_id == factory_id,
            AuditEvent.action.in_(("sap_mappings_imported", "sap_mappings_rejected")),
            AuditEvent.details["file"].as_string() == name,
            AuditEvent.details["file_size"].as_string() == str(signature[0]),
            AuditEvent.details["file_mtime_ns"].as_string() == str(signature[1]))
            .order_by(AuditEvent.occurred_at.desc(), AuditEvent.id.desc()).limit(1))
        if event is None:
            return None
        if event.action == "sap_mappings_imported":
            return signature, settings.processed_folder, None
        line = event.details.get("line")
        return signature, settings.failed_folder, f"{event.details['error']}:{line if line is not None else ''}"


def _log(message: str, **fields: Any) -> None:
    logger.info(message, extra={"fields": {"operation": "sap_import", **fields}})


def _scan_factory(database: Database, settings: SapImportSettings, state: ImportState, now: datetime) -> None:
    factory_id = settings.factory_id
    prefix = f"{factory_id}|"
    problem: str | None = None
    imported_any = False
    last_file: str | None = None
    rejection: str | None = None
    try:
        with os.scandir(settings.incoming_folder) as entries:
            candidates = []
            for entry in entries:
                if entry.name.lower().endswith(".csv") and entry.is_file(follow_symlinks=False):
                    try:
                        candidates.append((entry.stat(follow_symlinks=False).st_mtime_ns, entry.name, entry.path))
                    except OSError:
                        problem = "read_failed"
    except OSError:
        candidates = None
        problem = "incoming_unavailable"

    if candidates is not None:
        present = {prefix + path for _, _, path in candidates}
        for key in [key for key in (*state.seen, *state.pending_moves) if key.startswith(prefix) and key not in present]:
            state.seen.pop(key, None)
            state.pending_moves.pop(key, None)
        for _, name, path in sorted(candidates):
            key = prefix + path
            try:
                signature = _signature(path)
            except OSError:
                problem = "read_failed"
                continue
            pending = state.pending_moves.get(key)
            if pending is None and state.seen.get(key) == signature:
                pending = _completed_file(database, factory_id, name, signature, settings)
                if pending is not None:
                    state.pending_moves[key] = pending
            if pending is not None and pending[0] == signature:
                _, destination, note = pending
                try:
                    moved = _move(path, destination, now)
                    if note is not None:
                        code, _, line = note.partition(":")
                        _write_error_note(moved, code, int(line) if line else None)
                    state.pending_moves.pop(key, None)
                    _log("SAP picklist moved after an earlier failure", file=name)
                except OSError:
                    problem = "move_failed"
                continue
            state.pending_moves.pop(key, None)
            if state.seen.get(key) != signature:
                state.seen[key] = signature  # new or still changing: read it at a later round
                continue
            if len(name) > _FILE_NAME_MAX:
                error: PicklistError | None = PicklistError("file_name_too_long")
                rows: list[MappingRow] = []
            else:
                try:
                    content = _read_limited(path)
                    if _signature(path) != signature:
                        state.seen[key] = _signature(path)
                        continue
                except OSError:
                    problem = "read_failed"
                    continue
                try:
                    rows, error = parse_picklist(content), None
                except PicklistError as exc:
                    rows, error = [], exc
            state.seen.pop(key, None)
            last_file = name[:_FILE_NAME_MAX]
            if error is None:
                _import_rows(database, factory_id, last_file, rows, now, signature)
                imported_any = True
                _log("SAP picklist imported", file=name, rows=len(rows))
                destination, note = settings.processed_folder, None
            else:
                _record_rejection(database, factory_id, last_file, error, signature)
                rejection = f"rejected:{error.code}"
                _log("SAP picklist refused", file=name, error_code=error.code, line=error.line)
                destination = settings.failed_folder
                note = f"{error.code}:{error.line if error.line is not None else ''}"
            try:
                moved = _move(path, destination, now)
                if note is not None:
                    code, _, line = note.partition(":")
                    _write_error_note(moved, code, int(line) if line else None)
            except OSError:
                state.pending_moves[key] = (signature, destination, note)
                problem = "move_failed"

    with database.transaction() as session:
        row = session.get(SapImportSettings, factory_id, with_for_update=True)
        if row is None:
            return
        row.last_poll_at = now
        if imported_any:
            row.last_success_at = now
        if last_file is not None:
            row.last_file = last_file
        if problem is not None:
            row.last_error = problem
        elif rejection is not None:
            row.last_error = rejection
        elif imported_any or (row.last_error is not None and not row.last_error.startswith("rejected:")):
            row.last_error = None


def scan_once(database: Database, state: ImportState, now: datetime | None = None) -> None:
    """One round over every enabled Factory. A Factory's failure never stops the others."""
    now = now or datetime.now(UTC)
    with database.session() as session:
        rows = session.scalars(select(SapImportSettings).where(SapImportSettings.enabled.is_(True))).all()
        for row in rows:
            session.expunge(row)
    for row in rows:
        try:
            _scan_factory(database, row, state, now)
        except Exception as exc:  # noqa: BLE001 - the importer must never stop the server
            logger.warning("SAP import round failed", extra={"fields": {
                "operation": "sap_import", "error_type": type(exc).__name__}})
            try:
                with database.transaction() as session:
                    settings = session.get(SapImportSettings, row.factory_id, with_for_update=True)
                    if settings is not None:
                        settings.last_poll_at = now
                        settings.last_error = "internal_error"
            except Exception:  # noqa: BLE001
                pass


class SapImportWorker:
    """The background thread of `serve`: one round every POLL_SECONDS until stopped.

    A round reads the picklist folders, then writes the automatic exports (app.application.sap_export).
    """

    def __init__(self, database: Database, interval: float = POLL_SECONDS) -> None:
        self._database = database
        self._interval = interval
        self._stop = threading.Event()
        self._state = ImportState()
        self._thread = threading.Thread(target=self._run, name="sap-import", daemon=True)

    def start(self) -> None:
        self._thread.start()

    def stop(self, timeout: float = 5.0) -> None:
        """Ask the thread to stop and wait briefly; a round in progress finishes its current file."""
        self._stop.set()
        if self._thread.is_alive():
            self._thread.join(timeout)

    def _run(self) -> None:
        while not self._stop.is_set():
            from app.application import sap_export  # noqa: PLC0415

            for name, run in (("sap_import", lambda: scan_once(self._database, self._state)),
                              ("sap_export", lambda: sap_export.run_once(self._database))):
                try:
                    run()
                except Exception as exc:  # noqa: BLE001 - for example the database is not reachable
                    logger.warning("SAP round failed", extra={"fields": {
                        "operation": name, "error_type": type(exc).__name__}})
            self._stop.wait(self._interval)
