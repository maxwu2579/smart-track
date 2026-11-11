"""Clearing a Factory's production data: the one exception to "scan records are never deleted".

Before going live, the scans made while setting a machine up must go, or the real production would
find those barcodes already used (DUPLICATE). Only SUPER may do it (app.api.production_data), only
after a database backup succeeded, and only in one transaction:

- deleted: every scan of the Factory (event receipts, decisions, Reject Requests, History, the Barcode
  claims those scans made, the Batch field catalogue rows they created); optionally its Batches and
  its SAP -> DN mappings;
- never deleted: Products, Barcode Profiles, settings, accounts, the license, export templates,
  `history_setting_changes` and the audit log. One audit event records who cleared what.

Photos stay in the camera's FTP folder: V2 does not store them.
"""

import uuid
from collections.abc import Callable
from typing import Any

from sqlalchemy import delete, func, or_, select, text

from app.application import sap_export
from app.application.accounts import record_audit
from app.application.product_configuration import FactoryNotFoundError
from app.domain.scan_event import RejectState
from app.infrastructure.database import Database
from app.infrastructure.models import (
    Batch,
    BatchFieldCatalog,
    BatchProduct,
    CustomField,
    EventReceipt,
    Factory,
    GlobalBarcode,
    Product,
    RejectRequest,
    SapMapping,
    ScanDecision,
    ScanHistory,
)

# Receives nothing, takes the backup, returns the backup folder's name (never a full path).
BackupFunction = Callable[[], str]

# Locked for the whole transaction so no scan can be recorded while the Factory is being cleared.
_LOCKED_TABLES = ("event_receipts", "global_barcodes", "scan_decisions", "reject_requests", "scan_history",
                  "batch_field_catalog", "batches", "batch_products")


class ProductionDataError(Exception):
    """A refused clear. Nothing was deleted. The message is fixed text and safe to show."""

    def __init__(self, code: str, status: int, message: str) -> None:
        self.code = code
        self.status = status
        super().__init__(message)


def _pending_rejects(session, events) -> int:  # type: ignore[no-untyped-def]
    return session.scalar(select(func.count()).select_from(RejectRequest).where(
        RejectRequest.source_event_id.in_(events),
        RejectRequest.state.in_([RejectState.PENDING.value, RejectState.DISPATCHING.value]))) or 0


def _batch_fields(session, factory_id: uuid.UUID) -> int:  # type: ignore[no-untyped-def]
    return session.scalar(select(func.count()).select_from(CustomField).where(
        CustomField.factory_id == factory_id, CustomField.scope == "BATCH")) or 0


def _events(factory_id: uuid.UUID):  # type: ignore[no-untyped-def]
    return (select(EventReceipt.source_event_id).join(Product, Product.id == EventReceipt.product_id)
            .where(Product.factory_id == factory_id))


def _check(session, factory_id: uuid.UUID, include_batches: bool) -> None:  # type: ignore[no-untyped-def]
    if _pending_rejects(session, _events(factory_id)):
        raise ProductionDataError("reject_in_progress", 409,
                                  "A Reject Request is still pending or dispatching. Stop production first.")
    if include_batches and _batch_fields(session, factory_id):
        raise ProductionDataError("batch_fields_exist", 409,
                                  "Batch fixed fields refer to the Batches; they cannot be cleared.")


def clear(database: Database, factory_id: uuid.UUID, confirm_factory_code: str, *, include_batches: bool,
          include_sap_mappings: bool, backup: BackupFunction | None, actor: Any = None,
          station: Any = None) -> dict[str, Any]:
    """Back up the database, then delete the Factory's production data in one transaction.

    The backup is synchronous and can take tens of seconds; the request waits for it. Without a backup
    function (development and test, unless one is injected) or when it fails, nothing is deleted.
    Raises ProductionDataError (nothing deleted) or FactoryNotFoundError.
    """
    with database.session() as session:
        factory = session.get(Factory, factory_id)
        if factory is None:
            raise FactoryNotFoundError()
        if confirm_factory_code != factory.code:
            raise ProductionDataError("confirmation_mismatch", 422, "The Factory code does not match.")
        _check(session, factory_id, include_batches)

    if backup is None:
        raise ProductionDataError("backup_unavailable", 503, "No database backup is possible here; nothing was cleared.")
    try:
        backup_name = backup()
    except Exception:  # noqa: BLE001 - any failure means: do not delete
        raise ProductionDataError("backup_failed", 503, "The database backup failed; nothing was cleared.") from None

    deleted: dict[str, int] = {}
    with database.transaction() as session:
        session.execute(text(f"LOCK TABLE {', '.join(_LOCKED_TABLES)} IN SHARE ROW EXCLUSIVE MODE"))
        _check(session, factory_id, include_batches)  # again, now that no scan can start
        events = _events(factory_id).scalar_subquery()
        batches = select(Batch.id).where(Batch.factory_id == factory_id).scalar_subquery()

        def remove(name: str, statement) -> None:  # type: ignore[no-untyped-def]
            deleted[name] = session.execute(statement.execution_options(synchronize_session=False)).rowcount or 0

        # Foreign key order: everything that refers to a receipt goes before the receipts.
        remove("global_barcodes", delete(GlobalBarcode).where(GlobalBarcode.first_source_event_id.in_(events)))
        remove("reject_requests", delete(RejectRequest).where(RejectRequest.source_event_id.in_(events)))
        deleted.update(sap_export.forget_factory(session, factory_id, events))
        remove("scan_history", delete(ScanHistory).where(ScanHistory.source_event_id.in_(events)))
        remove("batch_field_catalog", delete(BatchFieldCatalog).where(
            or_(BatchFieldCatalog.batch_id.in_(batches), BatchFieldCatalog.first_source_event_id.in_(events))))
        remove("scan_decisions", delete(ScanDecision).where(ScanDecision.source_event_id.in_(events)))
        remove("event_receipts", delete(EventReceipt).where(EventReceipt.source_event_id.in_(events)))
        if include_batches:
            remove("batch_products", delete(BatchProduct).where(BatchProduct.factory_id == factory_id))
            remove("batches", delete(Batch).where(Batch.factory_id == factory_id))
        if include_sap_mappings:
            remove("sap_mappings", delete(SapMapping).where(SapMapping.factory_id == factory_id))

        record_audit(session, "production_data_cleared", actor=actor, station=station, factory_id=factory_id,
                     details={**deleted, "include_batches": include_batches,
                              "include_sap_mappings": include_sap_mappings, "backup": backup_name})
    return {"deleted": deleted, "backup": backup_name}


def counts(database: Database, factory_id: uuid.UUID) -> dict[str, int]:
    """What a clear would delete now, for the confirmation dialog."""
    with database.session() as session:
        if session.get(Factory, factory_id) is None:
            raise FactoryNotFoundError()
        events = _events(factory_id).scalar_subquery()
        return {
            "scans": session.scalar(select(func.count()).select_from(EventReceipt)
                                    .where(EventReceipt.source_event_id.in_(events))) or 0,
            "batches": session.scalar(select(func.count()).select_from(Batch).where(Batch.factory_id == factory_id)) or 0,
            "sap_mappings": session.scalar(select(func.count()).select_from(SapMapping)
                                           .where(SapMapping.factory_id == factory_id)) or 0,
            "pending_rejects": _pending_rejects(session, _events(factory_id)),
        }
