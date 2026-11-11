"""Processing one synthetic scan event (Phase 1.1E).

One transaction decides and records everything about an event, or nothing:

1. the event receipt and the global Barcode claim (the Phase 1.1D component,
   called inside this transaction; the claim is never committed on its own);
2. the scan decision, evaluated with the profile version that the receipt fixed;
3. for a RED decision, one Reject Request in state PENDING;
4. while History is on, one Scan History row, with the event's extra Camera
   fields and parser issues (Phase 1.1G-M1) and the snapshot of the operator
   fixed fields in force (Phase 1.1G-M2), and the Batch field catalogue entries
   for names that Batch has not recorded before (CAMERA and FIXED separately).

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

from sqlalchemy import func, select
from sqlalchemy.dialects.postgresql import insert
from sqlalchemy.exc import SQLAlchemyError
from sqlalchemy.orm import Session

from app.application.custom_fields import resolve_in_session
from app.application.history_setting import current_setting
from app.application.reject_dispatch import RejectRequestView, reasons_of, view_of
from app.application.scan_observations import (
    IdempotencyConflictError,
    RecordedObservation,
    claim_in_transaction,
)
from app.domain.camera_fields import (
    MAX_CATALOGUE_ENTRIES,
    name_key,
    stored_fields,
    stored_issues,
)
from app.domain.scan_event import (
    RedReason,
    RejectState,
    ScanEvent,
    ScanResult,
    evaluate,
)
from app.domain.sap_mapping import is_sap_code
from app.domain.scan_observation import BarcodeClaim
from app.infrastructure.database import (
    Database,
    DatabaseCommitOutcomeUnknownError,
    DatabaseError,
)
from app.infrastructure.models import (
    BarcodeProfileVersion,
    Batch,
    BatchFieldCatalog,
    EventReceipt,
    Factory,
    Product,
    RejectRequest,
    SapMapping,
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
    # Phase 1.1G-M1. Exactly the stored lists: None when History was off for
    # this scan or when the event carried none. Never evaluated.
    camera_fields: list[dict[str, object]] | None = None
    camera_field_issues: list[dict[str, object]] | None = None
    # Accepted names that are not columns of the scan's Batch because its
    # catalogue was full (D14). Derived from stored data, so a replay agrees.
    uncatalogued_field_names: tuple[str, ...] = ()
    # Phase 1.1G-M2. The stored snapshot of the operator fixed fields (D10):
    # None when History was off (D16) or when none applied. Never re-resolved.
    fixed_fields: list[dict[str, object]] | None = None
    uncatalogued_fixed_field_names: tuple[str, ...] = ()

    @property
    def traceability_recorded(self) -> bool:
        # The lists are kept exactly when the History row is.
        return self.history_recorded


def process_scan_event(
    database: Database,
    event: ScanEvent,
    *,
    station_id: uuid.UUID | None = None,
    factory_id: uuid.UUID | None = None,
    operator: tuple[uuid.UUID, str] | None = None,
    carton_extra: str | None = None,
) -> ProcessedScan:
    """Evaluates and records one scan event in one transaction.

    Safe to repeat with the same event ID and content. When the commit outcome
    is unknown the event is looked up once; if that does not settle it,
    DatabaseCommitOutcomeUnknownError is raised and the caller sends the same
    event again. It is never reported as not saved, and never as PASS.

    A station caller passes its station and Factory (see claim_in_transaction).
    """
    try:
        with database.transaction() as session:
            processed = process_in_transaction(session, event, station_id=station_id, factory_id=factory_id,
                                               operator=operator, carton_extra=carton_extra)
    except DatabaseCommitOutcomeUnknownError:
        reconciled = _reconcile(database, event, station_id)
        if reconciled is None:
            raise
        return reconciled
    return processed


def get_scan_event(
    database: Database, source_event_id: uuid.UUID, *, station_id: uuid.UUID | None = None
) -> ProcessedScan:
    """The committed outcome of an event.

    ScanEventNotFoundError means it is not there now. After an unknown commit
    outcome that is not proof that the event was never committed. With a station,
    only that station's events are found.
    """
    with database.session() as session:
        if station_id is not None:
            receipt = session.get(EventReceipt, source_event_id)
            if receipt is None or receipt.station_id != station_id:
                raise ScanEventNotFoundError()
        processed = _load(session, source_event_id, replayed=True)
    if processed is None:
        raise ScanEventNotFoundError()
    return processed


def process_in_transaction(
    session: Session,
    event: ScanEvent,
    *,
    station_id: uuid.UUID | None = None,
    factory_id: uuid.UUID | None = None,
    operator: tuple[uuid.UUID, str] | None = None,
    carton_extra: str | None = None,
) -> ProcessedScan:
    """Writes receipt, claim, decision, Reject Request and History in the caller's transaction.

    `operator` and `carton_extra` (the last 7 digits of the carton barcode the client selected the Batch
    with) are scan-time context, like the station: stored with the History row, not part of the
    event's fingerprint.
    """
    observation = event.observation
    recorded = claim_in_transaction(
        session,
        observation,
        fingerprint_version=event.fingerprint_version,
        fingerprint=event.fingerprint(),
        station_id=station_id,
        factory_id=factory_id,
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
    fixed: list[dict[str, object]] = []
    if history_enabled:
        # D7/D10/D16: the fixed fields in force, resolved here, in this
        # transaction, by one statement (one consistent configuration state), and
        # stored as an immutable snapshot. Never computed by a client; never
        # stored while History is off; never part of the decision above.
        product = session.get(Product, recorded.product_id)
        assert product is not None  # the receipt's foreign key
        factory = session.get(Factory, product.factory_id) if operator is not None else None
        recorded_operator = operator if factory is not None and factory.record_operator else None
        sap_code, dn_number, customer = _sap_snapshot(session, product)
        fixed = [
            field.stored()
            for field in resolve_in_session(
                session, factory_id=product.factory_id, product_id=product.id, batch_id=recorded.batch_id
            )
        ]
        # D6: the extra fields and issues are kept with the History row and
        # only with it. While History is off nothing of them is stored; the
        # receipt's fingerprint still binds them to the event ID.
        session.add(
            ScanHistory(
                source_event_id=recorded.source_event_id,
                barcode=observation.barcode,
                camera_score=observation.camera_score,
                camera_count=observation.camera_count,
                captured_at=event.captured_at,
                camera_fields=stored_fields(event.camera_fields) if event.camera_fields else None,
                camera_field_issues=(
                    stored_issues(event.camera_field_issues) if event.camera_field_issues else None
                ),
                fixed_fields=fixed or None,
                operator_user_id=recorded_operator[0] if recorded_operator else None,
                operator_username=recorded_operator[1] if recorded_operator else None,
                sap_code=sap_code,
                dn_number=dn_number,
                customer=customer,
                carton_extra=carton_extra if sap_code is not None else None,
            )
        )
    session.flush()
    if history_enabled and recorded.batch_id is not None:
        # Last, after every other write of this event (fixed lock order). The
        # two sources are separate catalogues (D8): CAMERA first, then FIXED.
        if event.camera_fields:
            _discover_fields(
                session, recorded.batch_id, recorded.source_event_id,
                [field.name for field in event.camera_fields], "CAMERA",
            )
        if fixed:
            _discover_fields(
                session, recorded.batch_id, recorded.source_event_id, [str(f["name"]) for f in fixed], "FIXED"
            )

    processed = _load(session, recorded.source_event_id, replayed=False)
    assert processed is not None
    return processed


def _sap_snapshot(session: Session, product: Product) -> tuple[str | None, str | None, str | None]:
    """The SAP code (a six-digit Product code) and what its mapping says now; None where there is nothing."""
    if not is_sap_code(product.code):
        return None, None, None
    mapping = session.get(SapMapping, (product.factory_id, product.code))
    if mapping is None:
        return product.code, None, None
    return product.code, mapping.dn_number, mapping.customer


def _profile_of(session: Session, recorded: RecordedObservation) -> BarcodeProfileVersion:
    profile = session.get(BarcodeProfileVersion, recorded.profile_version_id)
    # The receipt names a version of this very Product; anything else would
    # judge the scan by another Product's limits.
    if profile is None or profile.product_id != recorded.product_id:
        raise RuntimeError("the recorded profile version does not belong to the product")
    return profile


def _discover_fields(
    session: Session, batch_id: uuid.UUID, source_event_id: uuid.UUID, names: list[str], source: str
) -> None:
    """Adds the names this Batch has not recorded before to its catalogue of
    `source` (CAMERA since Phase 1.1G-M1, FIXED since M2; separate namespaces).

    The usual case - every name already known - reads one index range and
    takes no lock. Otherwise the Batch row is locked (FOR NO KEY UPDATE: it does
    not conflict with the FOR KEY SHARE the receipt's foreign key holds), so
    discoveries in one Batch run one at a time and the limit is counted
    exactly. New names are inserted in key order. Never updates or deletes.
    """
    spelled = {name_key(name): name for name in names}
    known = _catalogued(session, batch_id, spelled, source)
    if known == set(spelled):
        return
    session.execute(select(Batch.id).where(Batch.id == batch_id).with_for_update(key_share=True))
    known = _catalogued(session, batch_id, spelled, source)
    count = session.scalar(
        select(func.count())
        .select_from(BatchFieldCatalog)
        .where(BatchFieldCatalog.batch_id == batch_id, BatchFieldCatalog.source == source)
    )
    assert count is not None
    for key in sorted(set(spelled) - known):
        if count >= MAX_CATALOGUE_ENTRIES:
            # Still stored with the scan; reported, never a column.
            break
        inserted = session.execute(
            insert(BatchFieldCatalog)
            .values(
                batch_id=batch_id,
                source=source,
                name_key=key,
                display_name=spelled[key],
                first_source_event_id=source_event_id,
            )
            .on_conflict_do_nothing(index_elements=["batch_id", "source", "name_key"])
            .returning(BatchFieldCatalog.ordinal)
        ).scalar_one_or_none()
        if inserted is not None:
            count += 1


def _catalogued(session: Session, batch_id: uuid.UUID, spelled: dict[str, str], source: str) -> set[str]:
    return set(
        session.scalars(
            select(BatchFieldCatalog.name_key).where(
                BatchFieldCatalog.batch_id == batch_id,
                BatchFieldCatalog.source == source,
                BatchFieldCatalog.name_key.in_(sorted(spelled)),
            )
        )
    )


def _load(session: Session, source_event_id: uuid.UUID, *, replayed: bool) -> ProcessedScan | None:
    """What is stored for a scan event: receipt, decision and, when kept, the extra fields."""
    receipt = session.get(EventReceipt, source_event_id)
    decision = session.get(ScanDecision, source_event_id)
    if receipt is None or decision is None:
        # No decision: the ID is unknown, or belongs to a Phase 1.1D observation.
        return None
    profile = session.get(BarcodeProfileVersion, receipt.profile_version_id)
    assert profile is not None  # guaranteed by the foreign key
    request = session.get(RejectRequest, source_event_id)
    fields: list[dict[str, object]] | None = None
    issues: list[dict[str, object]] | None = None
    uncatalogued: tuple[str, ...] = ()
    fixed: list[dict[str, object]] | None = None
    uncatalogued_fixed: tuple[str, ...] = ()
    if decision.history_recorded:
        history = session.get(ScanHistory, source_event_id)
        assert history is not None  # a History row exists exactly when history_recorded
        fields, issues, fixed = history.camera_fields, history.camera_field_issues, history.fixed_fields
        if receipt.batch_id is not None:
            uncatalogued = _uncatalogued(session, receipt.batch_id, fields, "CAMERA")
            uncatalogued_fixed = _uncatalogued(session, receipt.batch_id, fixed, "FIXED")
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
        camera_fields=fields,
        camera_field_issues=issues,
        uncatalogued_field_names=uncatalogued,
        fixed_fields=fixed,
        uncatalogued_fixed_field_names=uncatalogued_fixed,
    )


def _uncatalogued(
    session: Session, batch_id: uuid.UUID, entries: list[dict[str, object]] | None, source: str
) -> tuple[str, ...]:
    """Stored names that are not columns of the Batch (its catalogue was full). Stable on replay."""
    if not entries:
        return ()
    spelled = {name_key(str(entry["name"])): str(entry["name"]) for entry in entries}
    known = _catalogued(session, batch_id, spelled, source)
    return tuple(str(entry["name"]) for entry in entries if name_key(str(entry["name"])) not in known)


def _reconcile(database: Database, event: ScanEvent, station_id: uuid.UUID | None = None) -> ProcessedScan | None:
    """After an unknown commit outcome: the committed result, or None if still unknown."""
    source_event_id = event.observation.source_event_id
    try:
        with database.session() as session:
            receipt = session.get(EventReceipt, source_event_id)
            if receipt is None:
                # Not proof that the commit did not happen. The outcome stays unknown.
                return None
            if receipt.station_id != station_id or (receipt.fingerprint_version, receipt.fingerprint) != (
                event.fingerprint_version,
                event.fingerprint(),
            ):
                raise IdempotencyConflictError()
            return _load(session, source_event_id, replayed=False)
    except (DatabaseError, SQLAlchemyError):
        return None
