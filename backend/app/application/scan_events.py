"""Processing one synthetic scan event (Phase 1.1E).

One transaction decides and records everything about an event, or nothing:

1. the event receipt and the global Barcode claim (the Phase 1.1D component,
   called inside this transaction; the claim is never committed on its own);
2. the scan decision, evaluated with the profile version that the receipt fixed;
3. for a RED decision, one Reject Request in state PENDING;
4. while History is on, one Scan History row.

The same event sent again returns what was committed: the original decision, the
original profile version and its limits. Nothing is evaluated again and nothing
is written, so a profile version added later cannot change an old event.

Nothing here calls a device. A Reject Request is dispatched by the client, and
only after this transaction has committed (app.application.reject_dispatch).

Not decided, and not invented here: the source of the Product context (P-28),
what a result without a usable one becomes (P-29), Batch lifecycle (P-12, P-13).
The context is supplied by the test caller; an unusable one is refused and
nothing is written, which is not a business outcome.
"""

import uuid
from dataclasses import dataclass
from datetime import datetime
from decimal import Decimal

from sqlalchemy.exc import SQLAlchemyError
from sqlalchemy.orm import Session

from app.application.history_setting import current_setting
from app.application.reject_dispatch import RejectRequestView, reasons_of, view_of
from app.application.scan_observations import (
    IdempotencyConflictError,
    RecordedObservation,
    claim_in_transaction,
)
from app.domain.scan_event import (
    SCAN_EVENT_FINGERPRINT_VERSION,
    RedReason,
    RejectState,
    ScanEvent,
    ScanResult,
    evaluate,
)
from app.domain.scan_observation import BarcodeClaim
from app.infrastructure.database import (
    Database,
    DatabaseCommitOutcomeUnknownError,
    DatabaseError,
)
from app.infrastructure.models import (
    BarcodeProfileVersion,
    EventReceipt,
    RejectRequest,
    ScanDecision,
    ScanHistory,
)


class ScanEventError(Exception):
    """Base class. Messages are fixed text and safe to show."""


class ScanEventNotFoundError(ScanEventError):
    def __init__(self) -> None:
        super().__init__("No scan event is recorded for this source event ID.")


@dataclass(frozen=True)
class ProcessedScan:
    """The committed outcome of a scan event. `replayed` is true when it already existed."""

    source_event_id: uuid.UUID
    result: ScanResult
    reasons: tuple[RedReason, ...]
    barcode_claim: BarcodeClaim
    product_id: uuid.UUID
    batch_id: uuid.UUID | None
    # The version fixed when the event was first processed, and the limits it holds.
    profile_version_id: uuid.UUID
    min_camera_score: Decimal
    expected_camera_count: int
    history_recorded: bool
    reject_request: RejectRequestView | None
    recorded_at: datetime
    replayed: bool


def process_scan_event(database: Database, event: ScanEvent) -> ProcessedScan:
    """Evaluates and records one scan event in one transaction.

    Safe to repeat with the same event ID and content. When the commit outcome
    is unknown the event is looked up once; if that does not settle it,
    DatabaseCommitOutcomeUnknownError is raised and the caller sends the same
    event again. It is never reported as not saved, and never as PASS.
    """
    try:
        with database.transaction() as session:
            processed = process_in_transaction(session, event)
    except DatabaseCommitOutcomeUnknownError:
        reconciled = _reconcile(database, event)
        if reconciled is None:
            raise
        return reconciled
    return processed


def get_scan_event(database: Database, source_event_id: uuid.UUID) -> ProcessedScan:
    """The committed outcome of an event.

    ScanEventNotFoundError means it is not there now. After an unknown commit
    outcome that is not proof that the event was never committed.
    """
    with database.session() as session:
        processed = _load(session, source_event_id, replayed=True)
    if processed is None:
        raise ScanEventNotFoundError()
    return processed


def process_in_transaction(session: Session, event: ScanEvent) -> ProcessedScan:
    """Writes receipt, claim, decision, Reject Request and History in the caller's transaction."""
    observation = event.observation
    recorded = claim_in_transaction(
        session,
        observation,
        fingerprint_version=SCAN_EVENT_FINGERPRINT_VERSION,
        fingerprint=event.fingerprint(),
    )
    if recorded.replayed:
        processed = _load(session, recorded.source_event_id, replayed=True)
        # A version 2 receipt and its decision are committed together.
        assert processed is not None
        return processed

    profile = _profile_of(session, recorded)
    decision = evaluate(
        barcode_claim=recorded.barcode_claim,
        camera_score=observation.camera_score,
        camera_count=observation.camera_count,
        min_camera_score=profile.min_camera_score,
        expected_camera_count=profile.expected_camera_count,
    )
    # Read once, here: this scan is recorded in History or not, consistently.
    history_enabled = current_setting(session).enabled

    session.add(
        ScanDecision(
            source_event_id=recorded.source_event_id,
            result=decision.result.value,
            is_duplicate=RedReason.DUPLICATE in decision.reasons,
            is_low_score=RedReason.LOW_SCORE in decision.reasons,
            is_count_too_short=RedReason.COUNT_TOO_SHORT in decision.reasons,
            history_recorded=history_enabled,
        )
    )
    session.flush()
    if decision.needs_reject_request:
        # One per event, whatever the number of reasons: the event ID is its key.
        # The Barcode is kept here whether History is on or off.
        session.add(
            RejectRequest(
                source_event_id=recorded.source_event_id,
                barcode=observation.barcode,
                state=RejectState.PENDING.value,
            )
        )
    if history_enabled:
        session.add(
            ScanHistory(
                source_event_id=recorded.source_event_id,
                barcode=observation.barcode,
                camera_score=observation.camera_score,
                camera_count=observation.camera_count,
                captured_at=event.captured_at,
            )
        )
    session.flush()

    processed = _load(session, recorded.source_event_id, replayed=False)
    assert processed is not None
    return processed


def _profile_of(session: Session, recorded: RecordedObservation) -> BarcodeProfileVersion:
    profile = session.get(BarcodeProfileVersion, recorded.profile_version_id)
    # The receipt names a version of this very Product; anything else would
    # judge the scan by another Product's limits.
    if profile is None or profile.product_id != recorded.product_id:
        raise RuntimeError("the recorded profile version does not belong to the product")
    return profile


def _load(session: Session, source_event_id: uuid.UUID, *, replayed: bool) -> ProcessedScan | None:
    """What is stored for a scan event. Reads the receipt and the decision, never History."""
    receipt = session.get(EventReceipt, source_event_id)
    decision = session.get(ScanDecision, source_event_id)
    if receipt is None or decision is None:
        # No decision: the ID is unknown, or belongs to a Phase 1.1D observation.
        return None
    profile = session.get(BarcodeProfileVersion, receipt.profile_version_id)
    assert profile is not None  # guaranteed by the foreign key
    request = session.get(RejectRequest, source_event_id)
    return ProcessedScan(
        source_event_id=receipt.source_event_id,
        result=ScanResult(decision.result),
        reasons=reasons_of(decision),
        barcode_claim=BarcodeClaim(receipt.barcode_claim),
        product_id=receipt.product_id,
        batch_id=receipt.batch_id,
        profile_version_id=profile.id,
        min_camera_score=profile.min_camera_score,
        expected_camera_count=profile.expected_camera_count,
        history_recorded=decision.history_recorded,
        reject_request=None if request is None else view_of(request, decision),
        recorded_at=receipt.created_at,
        replayed=replayed,
    )


def _reconcile(database: Database, event: ScanEvent) -> ProcessedScan | None:
    """After an unknown commit outcome: the committed result, or None if still unknown."""
    source_event_id = event.observation.source_event_id
    try:
        with database.session() as session:
            receipt = session.get(EventReceipt, source_event_id)
            if receipt is None:
                # Not proof that the commit did not happen. The outcome stays unknown.
                return None
            if (receipt.fingerprint_version, receipt.fingerprint) != (
                SCAN_EVENT_FINGERPRINT_VERSION,
                event.fingerprint(),
            ):
                raise IdempotencyConflictError()
            return _load(session, source_event_id, replayed=False)
    except (DatabaseError, SQLAlchemyError):
        return None
