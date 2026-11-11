"""History query (Phase 1.1G-M3-1): a read of what was recorded, never a recomputation.

A scan is listed exactly when it has a `scan_history` row, which the scan
transaction writes only while History is ON (requirements section 8). Scans
recorded while History was OFF, FAULT lines (never sent) and UNCONFIRMED scans
(whatever the backend did or did not record) are never fabricated as rows.

Every value comes from the scan's own records, written once and never changed:

- recorded time, Product, Batch, profile version: `event_receipts`;
- result and reasons: `scan_decisions`; Reject Request state: `reject_requests`;
- Barcode, Camera Score and Count, capture time, the CAMERA fields, the Camera
  field issues and the FIXED snapshot: `scan_history`;
- Score Threshold and Expected Count: the `barcode_profile_versions` row the
  receipt names. That row is the one the scan was evaluated with
  (`scan_events.process_in_transaction` evaluates with exactly the receipt's
  version) and is never updated or deleted (no code path; RESTRICT foreign key).
  Nothing is looked up from a Product's current configuration.

Order: newest first by the recorded time (`event_receipts.created_at`, full
microsecond precision), then by event ID: a total order. Paging is by keyset;
the cursor names the last row of a page and binds the filters, the order and,
with a Batch filter, the pinned column set (see `_Cursor`).

Columns (owner decision D11): with a Batch filter, the Batch's CAMERA and FIXED
catalogue entries as they were when the first page was read (pinned by the
highest catalogue ordinal of that Batch); values of names catalogued later,
or never catalogued (above the 64-entry limit), are in `other_fields`.
Without a Batch filter there are no per-field columns: every value is in
`other_fields`, labelled by its source. CAMERA and FIXED values are never merged.
"""

import base64
import binascii
import hashlib
import uuid
from dataclasses import dataclass
from datetime import UTC, datetime, timedelta
from decimal import Decimal
from typing import Any

from sqlalchemy import Select, and_, func, select, text, tuple_
from sqlalchemy.orm import Session

from app.application.batches import BatchNotFoundError
from app.application.product_configuration import ProductNotFoundError
from app.domain.camera_fields import name_key
from app.domain.scan_event import RedReason, RejectState, ScanResult
from app.domain.scan_observation import BARCODE_MAX_LENGTH
from app.infrastructure.database import Database
from app.infrastructure.models import (
    Batch,
    BatchFieldCatalog,
    BarcodeProfileVersion,
    EventReceipt,
    Factory,
    Product,
    RejectRequest,
    ScanDecision,
    ScanHistory,
)

PAGE_SIZE_DEFAULT = 100
PAGE_SIZE_MAX = 500
CURSOR_MAX_LENGTH = 400

SOURCES = ("CAMERA", "FIXED")

# The reason flags of a decision, in the fixed order every view uses.
_REASON_COLUMNS = (
    (RedReason.DUPLICATE, ScanDecision.is_duplicate),
    (RedReason.LOW_SCORE, ScanDecision.is_low_score),
    (RedReason.COUNT_TOO_SHORT, ScanDecision.is_count_too_short),
)


class HistoryError(Exception):
    pass


class InvalidHistoryQueryError(HistoryError):
    """A filter, page size or cursor was rejected. The rejected value is never quoted."""

    def __init__(self, field: str, message: str) -> None:
        super().__init__(f"{field}: {message}")
        self.field = field
        self.message = message


class HistoryColumnsChangedError(HistoryError):
    """The pinned column set of a cursor no longer matches the catalogue. Start again."""

    def __init__(self) -> None:
        super().__init__(
            "The column set of this History sequence cannot be reproduced. Read the first page again."
        )


class StoredHistoryShapeError(HistoryError):
    """A stored History row does not have the shape this code writes. Nothing is guessed."""


# --- filters --------------------------------------------------------------------------------


@dataclass(frozen=True)
class HistoryFilters:
    batch_id: uuid.UUID | None = None
    product_id: uuid.UUID | None = None
    # Inclusive lower and exclusive upper bound on the recorded time. Time-zone aware.
    recorded_from: datetime | None = None
    recorded_to: datetime | None = None
    # Exact, case-sensitive, byte-for-byte (the column is COLLATE "C"); never normalised.
    barcode: str | None = None
    result: ScanResult | None = None
    reason: RedReason | None = None
    # Not a user filter: the Factory a station caller is bound to (revision 0009).
    # None outside the station API. Part of the cursor digest.
    factory_id: uuid.UUID | None = None

    def validate(self) -> None:
        for field, value in (("recorded_from", self.recorded_from), ("recorded_to", self.recorded_to)):
            if value is not None and (value.tzinfo is None or value.utcoffset() is None):
                raise InvalidHistoryQueryError(field, "must include a time zone (UTC recommended)")
            # The instant must exist in UTC within year 1..9999: 0001-01-01T00:00+01:00 is year 0
            # in UTC and 9999-12-31T23:59:59-01:00 is year 10000. Checked here, first, because
            # the comparison below, the cursor digest and the query all convert to UTC.
            if value is not None:
                try:
                    value.astimezone(UTC)
                except OverflowError:
                    raise InvalidHistoryQueryError(field, "is outside the supported UTC time range") from None
        if (
            self.recorded_from is not None
            and self.recorded_to is not None
            and self.recorded_from >= self.recorded_to
        ):
            raise InvalidHistoryQueryError("recorded_to", "must be later than recorded_from")
        if self.barcode is not None:
            if not 1 <= len(self.barcode) <= BARCODE_MAX_LENGTH:
                raise InvalidHistoryQueryError(
                    "barcode", f"must be 1 to {BARCODE_MAX_LENGTH} characters"
                )
            if "\x00" in self.barcode:
                raise InvalidHistoryQueryError("barcode", "must not contain a NUL character")

    def digest(self) -> str:
        """Binds a cursor to these filters and to the order. Never contains the values themselves."""
        parts = (
            "order=recorded_desc,event_desc",
            f"batch={self.batch_id or ''}",
            f"product={self.product_id or ''}",
            f"from={_micros(self.recorded_from) if self.recorded_from else ''}",
            f"to={_micros(self.recorded_to) if self.recorded_to else ''}",
            # Length-prefixed, so no separator inside the Barcode can shift the fields.
            f"barcode={'' if self.barcode is None else str(len(self.barcode)) + ':' + self.barcode}",
            f"result={self.result.value if self.result else ''}",
            f"reason={self.reason.value if self.reason else ''}",
            f"factory={self.factory_id or ''}",
        )
        return hashlib.sha256("\n".join(parts).encode("utf-8")).hexdigest()[:32]


def _micros(moment: datetime) -> int:
    """Exact integer microseconds since the epoch (no float rounding)."""
    delta = moment.astimezone(UTC) - datetime(1970, 1, 1, tzinfo=UTC)
    return (delta.days * 86_400 + delta.seconds) * 1_000_000 + delta.microseconds


# --- cursor ---------------------------------------------------------------------------------


@dataclass(frozen=True)
class _Cursor:
    """Position after the last row of a page, plus what the next page must reproduce.

    `recorded` keeps the stored microseconds (never the displayed milliseconds).
    `pin` is the highest catalogue ordinal of the filtered Batch when the first page
    was read (None: no Batch filter, or the Batch had no entries); `pin_count` is the
    number of that Batch's entries up to `pin`, checked again on every page.
    """

    recorded: datetime
    source_event_id: uuid.UUID
    filters_digest: str
    pin: int | None
    pin_count: int

    def encode(self) -> str:
        raw = "|".join(
            (
                "h1",
                str(_micros(self.recorded)),
                str(self.source_event_id),
                self.filters_digest,
                "-" if self.pin is None else str(self.pin),
                str(self.pin_count),
            )
        )
        return base64.urlsafe_b64encode(raw.encode("ascii")).decode("ascii")

    @staticmethod
    def decode(text: str) -> "_Cursor":
        invalid = InvalidHistoryQueryError("cursor", "is not a valid cursor")
        if not text or len(text) > CURSOR_MAX_LENGTH:
            raise invalid
        try:
            raw = base64.urlsafe_b64decode(text.encode("ascii")).decode("ascii")
            version, micros, event, digest, pin, pin_count = raw.split("|")
            if version != "h1" or len(digest) != 32 or any(c not in "0123456789abcdef" for c in digest):
                raise ValueError
            cursor = _Cursor(
                recorded=_from_micros(int(micros)),
                source_event_id=uuid.UUID(event),
                filters_digest=digest,
                pin=None if pin == "-" else int(pin),
                pin_count=int(pin_count),
            )
        # Parsing only. OSError: a platform's time conversion refusing a value.
        except (ValueError, binascii.Error, UnicodeError, OverflowError, OSError):
            raise invalid from None
        # Canonical form only: anything that does not re-encode to the same text was not issued.
        if cursor.encode() != text or cursor.pin_count < 0 or (cursor.pin is None) != (cursor.pin_count == 0):
            raise invalid
        return cursor


_EPOCH = datetime(1970, 1, 1, tzinfo=UTC)
# 9999-12-31 23:59:59.999999 UTC, the last instant a datetime can hold.
_MAX_MICROS = 253_402_300_799_999_999


def _from_micros(value: int) -> datetime:
    """The instant `value` microseconds after the epoch, or ValueError outside 1970..9999.

    Pure date arithmetic: `datetime.fromtimestamp` depends on the platform's C runtime
    and raised OSError on Windows for times past year 3000 (an HTTP 500 instead of 422).
    """
    if not 0 <= value <= _MAX_MICROS:
        raise ValueError
    return _EPOCH + timedelta(microseconds=value)


# --- page -----------------------------------------------------------------------------------


@dataclass(frozen=True)
class HistoryColumn:
    source: str
    name_key: str
    display_name: str
    ordinal: int


@dataclass(frozen=True)
class ColumnValue:
    # False: this scan recorded no value for the column (shown as missing, never guessed).
    present: bool
    value: str | None


@dataclass(frozen=True)
class SourcedField:
    source: str
    name: str
    value: str


@dataclass(frozen=True)
class HistoryScan:
    source_event_id: uuid.UUID
    recorded_at: datetime
    captured_at: datetime
    factory_id: uuid.UUID
    factory_code: str
    product_id: uuid.UUID
    product_code: str
    product_name: str
    batch_id: uuid.UUID | None
    batch_code: str | None
    barcode: str
    operator: str | None
    # Revision 0016 snapshot: None when the Product code is not a SAP code, or the mapping was missing.
    sap_code: str | None
    dn_number: str | None
    customer: str | None
    carton_extra: str | None
    # Canonical fixed-point text of the stored numeric, scale as stored ("85.50").
    camera_score: str
    camera_count: int
    result: ScanResult
    reasons: tuple[RedReason, ...]
    reject_request_state: RejectState | None
    profile_version_id: uuid.UUID
    profile_version_number: int
    score_threshold: str
    expected_camera_count: int
    camera_fields: tuple[dict[str, Any], ...]
    camera_field_issues: tuple[dict[str, Any], ...]
    fixed_fields: tuple[dict[str, Any], ...]
    column_values: tuple[ColumnValue, ...]
    other_fields: tuple[SourcedField, ...]


@dataclass(frozen=True)
class HistoryPage:
    view: str  # "BATCH" (a Batch filter: pinned columns) or "ALL" (no per-field columns)
    columns: tuple[HistoryColumn, ...]
    column_set_version: int | None
    items: tuple[HistoryScan, ...]
    has_more: bool
    next_cursor: str | None


def decimal_text(value: Decimal) -> str:
    """Fixed-point text of a stored numeric, keeping its scale: 85.50 -> "85.50", never "8.55E+1"."""
    if not value.is_finite():
        raise StoredHistoryShapeError("a stored numeric is not finite")
    return format(value, "f")


def list_history(
    database: Database,
    filters: HistoryFilters,
    *,
    limit: int = PAGE_SIZE_DEFAULT,
    cursor: str | None = None,
) -> HistoryPage:
    """One page of recorded scans, newest first. Read only.

    Each page is read in one REPEATABLE READ, READ ONLY transaction, so its
    column set and its rows come from one snapshot. Pages are separate
    transactions: following the cursors never returns a scan twice and never
    reorders scans, but a scan whose transaction started before an earlier page
    was read and committed after it, with a recorded time newer than that page's
    cursor, is not on a later page; it is seen by reading the first page again.
    """
    if isinstance(limit, bool) or not isinstance(limit, int) or not 1 <= limit <= PAGE_SIZE_MAX:
        raise InvalidHistoryQueryError("limit", f"must be a whole number from 1 to {PAGE_SIZE_MAX}")
    filters.validate()
    digest = filters.digest()
    # The format is checked before a connection is taken.
    position = _Cursor.decode(cursor) if cursor is not None else None
    if position is not None:
        if position.filters_digest != digest:
            raise InvalidHistoryQueryError("cursor", "belongs to other filters; read the first page again")
        if filters.batch_id is None and position.pin is not None:
            raise InvalidHistoryQueryError("cursor", "is not a valid cursor")

    with database.session() as session:
        session.connection(execution_options={"isolation_level": "REPEATABLE READ"})
        session.execute(text("SET TRANSACTION READ ONLY"))

        if filters.product_id is not None and session.get(Product, filters.product_id) is None:
            raise ProductNotFoundError()
        columns: tuple[HistoryColumn, ...] = ()
        pin: int | None = None
        pin_count = 0
        if filters.batch_id is not None:
            if session.get(Batch, filters.batch_id) is None:
                raise BatchNotFoundError()
            if position is None:
                pin = session.execute(
                    select(func.max(BatchFieldCatalog.ordinal)).where(
                        BatchFieldCatalog.batch_id == filters.batch_id
                    )
                ).scalar_one()
            else:
                pin = position.pin
            columns = _columns(session, filters.batch_id, pin)
            pin_count = len(columns)
            if position is not None and pin_count != position.pin_count:
                raise HistoryColumnsChangedError()

        query = _query(filters)
        if position is not None:
            query = query.where(
                tuple_(EventReceipt.created_at, EventReceipt.source_event_id)
                < tuple_(*_anchor(session, position))
            )
        rows = session.execute(query.limit(limit + 1)).all()

    has_more = len(rows) > limit
    items = tuple(_scan(row, columns) for row in rows[:limit])
    next_cursor = None
    if has_more:
        last = rows[limit - 1]
        next_cursor = _Cursor(
            recorded=last.recorded_at,
            source_event_id=last.source_event_id,
            filters_digest=digest,
            pin=pin,
            pin_count=pin_count,
        ).encode()
    return HistoryPage(
        view="ALL" if filters.batch_id is None else "BATCH",
        columns=columns,
        column_set_version=pin,
        items=items,
        has_more=has_more,
        next_cursor=next_cursor,
    )


def _columns(session: Session, batch_id: uuid.UUID, pin: int | None) -> tuple[HistoryColumn, ...]:
    """The Batch's catalogue entries up to `pin`: CAMERA by ordinal, then FIXED by ordinal (M0 5.4)."""
    if pin is None:
        return ()
    entries = session.scalars(
        select(BatchFieldCatalog)
        .where(BatchFieldCatalog.batch_id == batch_id, BatchFieldCatalog.ordinal <= pin)
        .order_by(BatchFieldCatalog.source, BatchFieldCatalog.ordinal)
    ).all()
    return tuple(
        HistoryColumn(e.source, e.name_key, e.display_name, e.ordinal)
        for source in SOURCES
        for e in entries
        if e.source == source
    )


def _anchor(session: Session, position: _Cursor) -> tuple[datetime, uuid.UUID]:
    """The stored position a cursor names: a recorded scan with exactly that recorded time.

    A well-formed cursor that names no recorded scan, or another time, was never issued;
    reading from it could silently skip scans. This rejects made-up positions; it does not
    prove that this server issued the cursor (it is not signed).
    """
    stored = session.execute(
        select(EventReceipt.created_at)
        .join(ScanHistory, ScanHistory.source_event_id == EventReceipt.source_event_id)
        .where(EventReceipt.source_event_id == position.source_event_id)
    ).scalar_one_or_none()
    if stored is None or _micros(stored) != _micros(position.recorded):
        raise InvalidHistoryQueryError("cursor", "is not a valid cursor")
    return stored, position.source_event_id


def _query(filters: HistoryFilters) -> Select[Any]:
    query = (
        select(
            EventReceipt.source_event_id,
            EventReceipt.created_at.label("recorded_at"),
            EventReceipt.product_id,
            EventReceipt.batch_id,
            EventReceipt.profile_version_id,
            Product.code.label("product_code"),
            Product.name.label("product_name"),
            Product.factory_id,
            Factory.code.label("factory_code"),
            Batch.code.label("batch_code"),
            BarcodeProfileVersion.product_id.label("profile_product_id"),
            BarcodeProfileVersion.version_number.label("profile_version_number"),
            BarcodeProfileVersion.min_camera_score,
            BarcodeProfileVersion.expected_camera_count,
            ScanDecision.result,
            ScanDecision.is_duplicate,
            ScanDecision.is_low_score,
            ScanDecision.is_count_too_short,
            ScanHistory.barcode,
            ScanHistory.operator_username,
            ScanHistory.sap_code,
            ScanHistory.dn_number,
            ScanHistory.customer,
            ScanHistory.carton_extra,
            ScanHistory.camera_score,
            ScanHistory.camera_count,
            ScanHistory.captured_at,
            ScanHistory.camera_fields,
            ScanHistory.camera_field_issues,
            ScanHistory.fixed_fields,
            RejectRequest.state.label("reject_state"),
        )
        .select_from(EventReceipt)
        # Only scans with a History row: History OFF scans are never listed.
        .join(ScanHistory, ScanHistory.source_event_id == EventReceipt.source_event_id)
        .join(ScanDecision, ScanDecision.source_event_id == EventReceipt.source_event_id)
        .join(Product, Product.id == EventReceipt.product_id)
        .join(Factory, Factory.id == Product.factory_id)
        .join(BarcodeProfileVersion, BarcodeProfileVersion.id == EventReceipt.profile_version_id)
        .outerjoin(Batch, Batch.id == EventReceipt.batch_id)
        .outerjoin(RejectRequest, RejectRequest.source_event_id == EventReceipt.source_event_id)
        .order_by(EventReceipt.created_at.desc(), EventReceipt.source_event_id.desc())
    )
    conditions = []
    if filters.batch_id is not None:
        conditions.append(EventReceipt.batch_id == filters.batch_id)
    if filters.product_id is not None:
        conditions.append(EventReceipt.product_id == filters.product_id)
    if filters.recorded_from is not None:
        conditions.append(EventReceipt.created_at >= filters.recorded_from)
    if filters.recorded_to is not None:
        conditions.append(EventReceipt.created_at < filters.recorded_to)
    if filters.barcode is not None:
        conditions.append(ScanHistory.barcode == filters.barcode)
    if filters.result is not None:
        conditions.append(ScanDecision.result == filters.result.value)
    if filters.reason is not None:
        conditions.append(dict(_REASON_COLUMNS)[filters.reason].is_(True))
    if filters.factory_id is not None:
        conditions.append(Product.factory_id == filters.factory_id)
    return query.where(and_(*conditions)) if conditions else query


# --- rows -----------------------------------------------------------------------------------


def _array(value: object, what: str) -> list[dict[str, Any]]:
    if value is None:
        return []
    if not isinstance(value, list) or not all(isinstance(item, dict) for item in value):
        raise StoredHistoryShapeError(f"stored {what} is not an array of objects")
    return value


def _camera_fields(value: object) -> tuple[dict[str, Any], ...]:
    out = []
    for item in _array(value, "camera_fields"):
        position, name, text = item.get("position"), item.get("name"), item.get("value")
        if type(position) is not int or not isinstance(name, str) or not isinstance(text, str) or len(item) != 3:
            raise StoredHistoryShapeError("a stored Camera field has an unexpected shape")
        out.append({"position": position, "name": name, "value": text})
    return tuple(out)


def _issues(value: object) -> tuple[dict[str, Any], ...]:
    out = []
    for item in _array(value, "camera_field_issues"):
        position, name, code = item.get("position"), item.get("name"), item.get("code")
        if type(position) is not int or not (name is None or isinstance(name, str)) or not isinstance(code, str) or len(item) != 3:
            raise StoredHistoryShapeError("a stored Camera field issue has an unexpected shape")
        out.append({"position": position, "name": name, "code": code})
    return tuple(out)


def _fixed_fields(value: object) -> tuple[dict[str, Any], ...]:
    out = []
    for item in _array(value, "fixed_fields"):
        name, text, scope = item.get("name"), item.get("value"), item.get("scope")
        field_id, version = item.get("custom_field_id"), item.get("version")
        if (
            not isinstance(name, str) or not isinstance(text, str) or scope not in ("FACTORY", "PRODUCT", "BATCH")
            or not isinstance(field_id, str) or type(version) is not int or len(item) != 5
        ):
            raise StoredHistoryShapeError("a stored fixed field has an unexpected shape")
        try:
            uuid.UUID(field_id)
        except ValueError:
            raise StoredHistoryShapeError("a stored fixed field has an unexpected shape") from None
        out.append({"name": name, "value": text, "scope": scope, "custom_field_id": field_id, "version": version})
    return tuple(out)


def _scan(row: Any, columns: tuple[HistoryColumn, ...]) -> HistoryScan:
    if row.profile_product_id != row.product_id:
        # The receipt names a version of its own Product; anything else is not this scan's limit.
        raise StoredHistoryShapeError("the recorded profile version does not belong to the scan's Product")
    camera = _camera_fields(row.camera_fields)
    fixed = _fixed_fields(row.fixed_fields)
    sourced = [SourcedField("CAMERA", f["name"], f["value"]) for f in camera] + [
        SourcedField("FIXED", f["name"], f["value"]) for f in fixed
    ]
    by_key = {(field.source, name_key(field.name)): field for field in sourced}
    pinned = {(column.source, column.name_key) for column in columns}
    return HistoryScan(
        source_event_id=row.source_event_id,
        recorded_at=row.recorded_at.astimezone(UTC),
        captured_at=row.captured_at.astimezone(UTC),
        factory_id=row.factory_id,
        factory_code=row.factory_code,
        product_id=row.product_id,
        product_code=row.product_code,
        product_name=row.product_name,
        batch_id=row.batch_id,
        batch_code=row.batch_code,
        barcode=row.barcode,
        operator=row.operator_username,
        sap_code=row.sap_code,
        dn_number=row.dn_number,
        customer=row.customer,
        carton_extra=row.carton_extra,
        camera_score=decimal_text(row.camera_score),
        camera_count=row.camera_count,
        result=ScanResult(row.result),
        reasons=tuple(reason for reason, column in _REASON_COLUMNS if getattr(row, column.key)),
        reject_request_state=None if row.reject_state is None else RejectState(row.reject_state),
        profile_version_id=row.profile_version_id,
        profile_version_number=row.profile_version_number,
        score_threshold=decimal_text(row.min_camera_score),
        expected_camera_count=row.expected_camera_count,
        camera_fields=camera,
        camera_field_issues=_issues(row.camera_field_issues),
        fixed_fields=fixed,
        column_values=tuple(
            ColumnValue(True, by_key[key].value) if (key := (c.source, c.name_key)) in by_key else ColumnValue(False, None)
            for c in columns
        ),
        other_fields=tuple(f for f in sourced if (f.source, name_key(f.name)) not in pinned),
    )
