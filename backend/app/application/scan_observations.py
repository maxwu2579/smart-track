"""Recording a scan observation: event idempotency and the global Barcode claim (Phase 1.1D).

For one observation this answers two things, in one transaction:

- was this source event recorded before? Then its original result is returned
  (same content) or the request is refused as a conflict (different content);
- is its Barcode the first occurrence in the whole database, or a duplicate?

The primary keys of `event_receipts` and `global_barcodes` decide both. No
query made beforehand and no in-process lock is relied on.

This is not the scan-processing engine. Nothing here evaluates Camera Score,
Camera Count or format rules, and nothing creates a Reject request. Phase 1.1E
adds the scan decision and the Reject request to the same transaction by calling
`claim_in_transaction` from its own unit of work; the claim must never be
committed on its own ahead of them.

Not decided, and not invented here: where the Product context comes from
(P-28), and what a complete result without a usable one becomes (P-29). An
observation whose Product does not exist or has no profile version is refused
and nothing is written; that refusal is not a business outcome.

Neither table is ever updated or deleted from, whatever happens to Batches,
History settings or profiles.
"""

import uuid
from dataclasses import dataclass
from datetime import datetime

from sqlalchemy import select
from sqlalchemy.exc import SQLAlchemyError
from sqlalchemy.dialects.postgresql import insert
from sqlalchemy.orm import Session

from app.application.batches import BatchNotFoundError, ProductFactoryMismatchError
from app.application.product_configuration import ProductNotFoundError
from app.domain.scan_observation import FINGERPRINT_VERSION, BarcodeClaim, ScanObservation
from app.infrastructure.database import (
    Database,
    DatabaseCommitOutcomeUnknownError,
    DatabaseError,
)
from app.infrastructure.models import (
    BarcodeProfileVersion,
    Batch,
    EventReceipt,
    GlobalBarcode,
    Product,
)


class ScanObservationError(Exception):
    """Base class. Messages are fixed text and safe to show."""


class IdempotencyConflictError(ScanObservationError):
    def __init__(self) -> None:
        super().__init__(
            "This source event ID was already recorded with different content."
            " Nothing was changed."
        )


class ProductContextNotUsableError(ScanObservationError):
    def __init__(self) -> None:
        super().__init__(
            "The product has no barcode profile, so it cannot be used as the product context"
            " of an observation. Nothing was recorded."
        )


class EventReceiptNotFoundError(ScanObservationError):
    def __init__(self) -> None:
        super().__init__("No receipt is recorded for this source event ID.")


@dataclass(frozen=True)
class RecordedObservation:
    """The committed receipt of an event. `replayed` is true when it already existed."""

    source_event_id: uuid.UUID
    barcode_claim: BarcodeClaim
    product_id: uuid.UUID
    profile_version_id: uuid.UUID
    batch_id: uuid.UUID | None
    recorded_at: datetime
    replayed: bool


def record_observation(database: Database, observation: ScanObservation) -> RecordedObservation:
    """Records one observation in one transaction and returns its receipt.

    Safe to repeat with the same event ID and content: the original result comes
    back. When the commit outcome is unknown the receipt is looked up once; if
    that does not settle it, DatabaseCommitOutcomeUnknownError is raised and the
    caller sends the same observation again. It is never reported as not saved.
    """
    try:
        with database.transaction() as session:
            recorded = claim_in_transaction(session, observation)
    except DatabaseCommitOutcomeUnknownError:
        reconciled = _reconcile(database, observation)
        if reconciled is None:
            raise
        return reconciled
    return recorded


def get_receipt(database: Database, source_event_id: uuid.UUID) -> RecordedObservation:
    """The receipt of an event.

    EventReceiptNotFoundError means it is not there now. After an unknown commit
    outcome that is not proof that the event was never committed.
    """
    with database.session() as session:
        receipt = session.get(EventReceipt, source_event_id)
    if receipt is None:
        raise EventReceiptNotFoundError()
    return _recorded(receipt, replayed=True)


def claim_in_transaction(
    session: Session,
    observation: ScanObservation,
    *,
    fingerprint_version: int = FINGERPRINT_VERSION,
    fingerprint: str | None = None,
    station_id: uuid.UUID | None = None,
    factory_id: uuid.UUID | None = None,
) -> RecordedObservation:
    """Writes the receipt and the Barcode claim inside the caller's transaction.

    Nothing is committed here. If the caller's transaction rolls back, neither
    the receipt nor the key remains.

    A caller whose event carries more than an observation (Phase 1.1E) passes
    its own fingerprint and version. An event ID recorded under another version
    is then a conflict, never a replay.

    A station caller (revision 0009) passes its station and Factory. The receipt
    records the station; an event ID recorded by another station (or without one)
    is a conflict, never a replay, so nothing of it is returned. A Product of
    another Factory is reported as not found.
    """
    if fingerprint is None:
        fingerprint = observation.fingerprint()

    # The usual retry: nothing to write, and the Product context is not looked
    # at again. The INSERT below is what protects against two first submissions.
    existing = session.get(EventReceipt, observation.source_event_id)
    if existing is not None:
        return _replay(existing, fingerprint_version, fingerprint, station_id)

    product_id, profile_version_id, batch_id = _resolve_context(session, observation, factory_id)

    inserted = session.execute(
        insert(EventReceipt)
        .values(
            source_event_id=observation.source_event_id,
            fingerprint_version=fingerprint_version,
            fingerprint=fingerprint,
            product_id=product_id,
            profile_version_id=profile_version_id,
            batch_id=batch_id,
            station_id=station_id,
            # Final for an empty read. For a Barcode it is set below, before
            # anything outside this transaction can see the row.
            barcode_claim=BarcodeClaim.NOT_APPLICABLE,
        )
        .on_conflict_do_nothing(index_elements=["source_event_id"])
        .returning(EventReceipt.source_event_id)
    ).scalar_one_or_none()
    receipt = session.scalars(
        select(EventReceipt).where(EventReceipt.source_event_id == observation.source_event_id)
    ).one()
    if inserted is None:
        # Another transaction committed this event ID after the read above.
        return _replay(receipt, fingerprint_version, fingerprint, station_id)

    if observation.has_barcode:
        # One statement decides "first or duplicate". A concurrent transaction
        # holding the same new Barcode makes this wait: it then finds the key
        # taken (that one committed) or takes it (that one rolled back).
        claimed = session.execute(
            insert(GlobalBarcode)
            .values(
                barcode=observation.barcode, first_source_event_id=observation.source_event_id
            )
            .on_conflict_do_nothing(index_elements=["barcode"])
            .returning(GlobalBarcode.first_source_event_id)
        ).scalar_one_or_none()
        receipt.barcode_claim = (
            BarcodeClaim.FIRST_OCCURRENCE if claimed is not None else BarcodeClaim.DUPLICATE
        )
        session.flush()
    return _recorded(receipt, replayed=False)


def _resolve_context(
    session: Session, observation: ScanObservation, factory_id: uuid.UUID | None = None
) -> tuple[uuid.UUID, uuid.UUID, uuid.UUID | None]:
    product = session.get(Product, observation.product_id)
    if product is None or (factory_id is not None and product.factory_id != factory_id):
        # A station never learns whether a Product of another Factory exists.
        raise ProductNotFoundError()
    if observation.batch_id is not None:
        batch = session.get(Batch, observation.batch_id)
        if batch is None:
            raise BatchNotFoundError()
        if batch.factory_id != product.factory_id:
            raise ProductFactoryMismatchError()
    # The version in force. It is recorded, not evaluated.
    profile_version_id = session.scalars(
        select(BarcodeProfileVersion.id)
        .where(BarcodeProfileVersion.product_id == product.id)
        .order_by(BarcodeProfileVersion.version_number.desc())
        .limit(1)
    ).one_or_none()
    if profile_version_id is None:
        raise ProductContextNotUsableError()
    return product.id, profile_version_id, observation.batch_id


def _replay(
    receipt: EventReceipt, fingerprint_version: int, fingerprint: str, station_id: uuid.UUID | None = None
) -> RecordedObservation:
    if receipt.station_id != station_id:
        # Another station's event (or an unowned one): never its outcome, never a change.
        raise IdempotencyConflictError()
    if (receipt.fingerprint_version, receipt.fingerprint) != (fingerprint_version, fingerprint):
        raise IdempotencyConflictError()
    # What was stored, as stored: nothing is evaluated again.
    return _recorded(receipt, replayed=True)


def _reconcile(database: Database, observation: ScanObservation) -> RecordedObservation | None:
    """After an unknown commit outcome: the committed receipt, or None if still unknown."""
    try:
        with database.session() as session:
            receipt = session.get(EventReceipt, observation.source_event_id)
    except (DatabaseError, SQLAlchemyError):
        return None
    if receipt is None:
        # Not proof that the commit did not happen. The outcome stays unknown.
        return None
    if receipt.station_id is not None or (receipt.fingerprint_version, receipt.fingerprint) != (
        FINGERPRINT_VERSION,
        observation.fingerprint(),
    ):
        raise IdempotencyConflictError()
    return _recorded(receipt, replayed=False)


def _recorded(receipt: EventReceipt, *, replayed: bool) -> RecordedObservation:
    return RecordedObservation(
        source_event_id=receipt.source_event_id,
        barcode_claim=BarcodeClaim(receipt.barcode_claim),
        product_id=receipt.product_id,
        profile_version_id=receipt.profile_version_id,
        batch_id=receipt.batch_id,
        recorded_at=receipt.created_at,
        replayed=replayed,
    )
