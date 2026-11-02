"""Dispatch state of Reject Requests (Phase 1.1E).

The backend owns the state; the client owns the FakePLC call. The backend never
calls a device, and nothing here dispatches, resends or expires anything by
itself.

    PENDING --start(attempt)--> DISPATCHING --result--> DISPATCHED
                                                     |-> DISPATCH_FAILED
                                                     '-> UNCERTAIN

- A request accepts exactly one attempt ID, ever. Starting records it durably
  before the client may call the driver.
- Repeating the start with the same attempt ID while DISPATCHING returns the same
  authorisation: the client whose first answer was lost learns it may make its
  one call. Any other start is not authorised.
- An attempt authorises at most one driver call. That, and never starting a
  dispatch for a request found later, are obligations of the client.
- DISPATCHED means the adapter reported success. It is not proof of a PLC write
  or of a physical rejection.

No timing rule exists (P-07 is undecided): a request that stays PENDING or
DISPATCHING is reported as a warning for as long as it stays there.

Warnings are read in pages, newest first, and every page says how many warnings
exist in total and whether more remain: a reader can never mistake one page for
the whole backlog. See `list_warnings`.
"""

import base64
import binascii
import uuid
from dataclasses import dataclass
from datetime import datetime

from sqlalchemy import func, select, tuple_
from sqlalchemy.orm import Session

from app.domain.scan_event import DISPATCH_OUTCOMES, RedReason, RejectState
from app.infrastructure.database import Database
from app.infrastructure.models import EventReceipt, RejectRequest, ScanDecision

WARNINGS_PAGE_SIZE_DEFAULT = 50
WARNINGS_PAGE_SIZE_MAX = 200

# What still needs attention, by state. DISPATCHING is uncertain until a result
# arrives: a client that crashed mid-attempt leaves the request there.
_WARNINGS = {
    RejectState.PENDING: "NOT_DISPATCHED",
    RejectState.DISPATCHING: "OUTCOME_UNCERTAIN",
    RejectState.UNCERTAIN: "OUTCOME_UNCERTAIN",
    RejectState.DISPATCH_FAILED: "DISPATCH_FAILED",
    RejectState.DISPATCHED: None,
}


class RejectDispatchError(Exception):
    """Base class. Messages are fixed text and safe to show."""


class RejectRequestNotFoundError(RejectDispatchError):
    def __init__(self) -> None:
        super().__init__("No reject request exists for this source event ID.")


class DispatchNotStartedError(RejectDispatchError):
    def __init__(self) -> None:
        super().__init__("No dispatch attempt was started for this reject request.")


class DispatchAttemptMismatchError(RejectDispatchError):
    def __init__(self) -> None:
        super().__init__("The reject request belongs to a different dispatch attempt.")


class InvalidWarningsPageError(RejectDispatchError):
    """A page size or cursor was rejected. The value is never quoted."""

    def __init__(self, field: str, message: str) -> None:
        super().__init__(f"{field}: {message}")
        self.field = field
        self.message = message


class DispatchResultConflictError(RejectDispatchError):
    def __init__(self) -> None:
        super().__init__("A different result is already recorded for this dispatch attempt.")


@dataclass(frozen=True)
class RejectRequestView:
    source_event_id: uuid.UUID
    barcode: str
    reasons: tuple[RedReason, ...]
    state: RejectState
    # None, NOT_DISPATCHED, OUTCOME_UNCERTAIN or DISPATCH_FAILED.
    warning: str | None
    dispatch_attempt_id: uuid.UUID | None
    dispatch_started_at: datetime | None
    dispatch_result_at: datetime | None
    created_at: datetime


def reasons_of(decision: ScanDecision) -> tuple[RedReason, ...]:
    flags = (
        (RedReason.DUPLICATE, decision.is_duplicate),
        (RedReason.LOW_SCORE, decision.is_low_score),
        (RedReason.COUNT_TOO_SHORT, decision.is_count_too_short),
    )
    return tuple(reason for reason, applies in flags if applies)


def view_of(request: RejectRequest, decision: ScanDecision) -> RejectRequestView:
    state = RejectState(request.state)
    return RejectRequestView(
        source_event_id=request.source_event_id,
        barcode=request.barcode,
        reasons=reasons_of(decision),
        state=state,
        warning=_WARNINGS[state],
        dispatch_attempt_id=request.dispatch_attempt_id,
        dispatch_started_at=request.dispatch_started_at,
        dispatch_result_at=request.dispatch_result_at,
        created_at=request.created_at,
    )


def _view(session: Session, request: RejectRequest) -> RejectRequestView:
    decision = session.get(ScanDecision, request.source_event_id)
    assert decision is not None  # guaranteed by the foreign key
    return view_of(request, decision)


def _check_owner(session: Session, source_event_id: uuid.UUID, station_id: uuid.UUID | None) -> None:
    """With a station (revision 0009): only the station that submitted the event may see or change it.

    Another station's request, and a request of an event recorded without a station,
    are reported as not found: nothing about them is returned or changed.
    """
    if station_id is None:
        return
    receipt = session.get(EventReceipt, source_event_id)
    if receipt is None or receipt.station_id != station_id:
        raise RejectRequestNotFoundError()


def _locked(session: Session, source_event_id: uuid.UUID, station_id: uuid.UUID | None = None) -> RejectRequest:
    _check_owner(session, source_event_id, station_id)
    # The row lock makes simultaneous calls for one request take turns, so each
    # decides on the state the previous one committed.
    request = session.get(RejectRequest, source_event_id, with_for_update=True)
    if request is None:
        raise RejectRequestNotFoundError()
    return request


def get_reject_request(
    database: Database, source_event_id: uuid.UUID, *, station_id: uuid.UUID | None = None
) -> RejectRequestView:
    with database.session() as session:
        _check_owner(session, source_event_id, station_id)
        request = session.get(RejectRequest, source_event_id)
        if request is None:
            raise RejectRequestNotFoundError()
        return _view(session, request)


@dataclass(frozen=True)
class WarningsPage:
    """One page of the Reject Requests that are not DISPATCHED, newest first."""

    items: tuple[RejectRequestView, ...]
    # Every warning that existed when this page was read, not only those on it.
    total_count: int
    # True when warnings older than the last item of this page exist.
    has_more: bool
    # Pass it back to read the next (older) page. None exactly when has_more is false.
    next_cursor: str | None


def _encode_cursor(created_at: datetime, source_event_id: uuid.UUID) -> str:
    raw = f"{created_at.isoformat()}|{source_event_id}"
    return base64.urlsafe_b64encode(raw.encode("ascii")).decode("ascii")


def _decode_cursor(cursor: str) -> tuple[datetime, uuid.UUID]:
    try:
        raw = base64.urlsafe_b64decode(cursor.encode("ascii")).decode("ascii")
        created_at_text, _, id_text = raw.partition("|")
        created_at = datetime.fromisoformat(created_at_text)
        source_event_id = uuid.UUID(id_text)
    except (ValueError, binascii.Error, UnicodeError):
        raise InvalidWarningsPageError("cursor", "is not a valid cursor") from None
    if created_at.tzinfo is None or _encode_cursor(created_at, source_event_id) != cursor:
        raise InvalidWarningsPageError("cursor", "is not a valid cursor")
    return created_at, source_event_id


def _anchor(
    session: Session, created_at: datetime, source_event_id: uuid.UUID
) -> tuple[datetime, uuid.UUID]:
    """The stored position a decoded cursor names, or a refusal.

    A well-formed cursor that names no stored Reject Request, or names one with
    a creation time other than the stored one, is a position that was never
    issued: reading from it would silently skip warnings. The request need not
    still be a warning. This rejects made-up positions; it does not prove that
    the server issued the cursor.
    """
    stored = session.execute(
        select(RejectRequest.created_at).where(RejectRequest.source_event_id == source_event_id)
    ).scalar_one_or_none()
    if stored is None or stored != created_at:
        raise InvalidWarningsPageError("cursor", "is not a valid cursor")
    return stored, source_event_id


def list_warnings(
    database: Database,
    *,
    limit: int = WARNINGS_PAGE_SIZE_DEFAULT,
    cursor: str | None = None,
    station_id: uuid.UUID | None = None,
) -> WarningsPage:
    """One page of the Reject Requests that are not DISPATCHED. Not a search of scans.

    Newest first: by creation time descending, then by event ID descending. The
    event ID is unique, so the order is total even when creation times are equal.

    Paging is by position in that order (a keyset), not by offset: the cursor of
    a page names its last item, and the next page holds what is strictly older.
    Both parts of the key are fixed when a request is created and never change,
    so following the cursors reaches every request that is still a warning,
    never the same one twice, whatever happens in between.

    A cursor must name a stored Reject Request together with its stored
    creation time (see `_anchor`); the page then starts from that stored
    position. The request may have become DISPATCHED since.

    What changes between two page reads is reflected, not hidden:

    - a request that became DISPATCHED is no longer listed on later pages;
    - a warning created after the first page was read is newer than every
      cursor and is seen only by starting again from the first page;
    - `total_count` is counted at each page read and may differ between pages;
      within one read, the count and the items are separate statements under
      READ COMMITTED and may differ by what was committed between them.

    Nothing here dispatches, resends, expires or resolves a request.

    With a station (revision 0009) only that station's requests are listed and counted.
    """
    if isinstance(limit, bool) or not isinstance(limit, int):
        raise InvalidWarningsPageError("limit", "must be a whole number")
    if not 1 <= limit <= WARNINGS_PAGE_SIZE_MAX:
        raise InvalidWarningsPageError(
            "limit", f"must be between 1 and {WARNINGS_PAGE_SIZE_MAX}"
        )
    # The format is checked before a connection is taken.
    position = _decode_cursor(cursor) if cursor is not None else None
    is_warning = RejectRequest.state != RejectState.DISPATCHED.value
    if station_id is not None:
        is_warning = is_warning & RejectRequest.source_event_id.in_(
            select(EventReceipt.source_event_id).where(EventReceipt.station_id == station_id)
        )
    page = (
        select(RejectRequest, ScanDecision)
        .join(ScanDecision, ScanDecision.source_event_id == RejectRequest.source_event_id)
        .where(is_warning)
        .order_by(RejectRequest.created_at.desc(), RejectRequest.source_event_id.desc())
        # One more than asked for: its presence is what "has more" means.
        .limit(limit + 1)
    )
    with database.session() as session:
        if position is not None:
            page = page.where(
                tuple_(RejectRequest.created_at, RejectRequest.source_event_id)
                < tuple_(*_anchor(session, *position))
            )
        total_count = session.execute(
            select(func.count()).select_from(RejectRequest).where(is_warning)
        ).scalar_one()
        rows = session.execute(page).all()
    has_more = len(rows) > limit
    items = tuple(view_of(request, decision) for request, decision in rows[:limit])
    return WarningsPage(
        items=items,
        total_count=total_count,
        has_more=has_more,
        next_cursor=(
            _encode_cursor(items[-1].created_at, items[-1].source_event_id) if has_more else None
        ),
    )


def start_dispatch(
    database: Database,
    *,
    source_event_id: uuid.UUID,
    attempt_id: uuid.UUID,
    station_id: uuid.UUID | None = None,
) -> tuple[RejectRequestView, bool]:
    """Authorises one dispatch attempt. Returns the request and whether `attempt_id` may call.

    Authorised only when this call moved the request out of PENDING, or when the
    request is still DISPATCHING under this same attempt ID. If the commit
    outcome of this call is unknown, the client must not call the driver; it
    repeats the call with the same attempt ID.
    """
    with database.transaction() as session:
        request = _locked(session, source_event_id, station_id)
        if request.state == RejectState.PENDING:
            request.state = RejectState.DISPATCHING.value
            request.dispatch_attempt_id = attempt_id
            request.dispatch_started_at = func.now()
            session.flush()
            session.refresh(request)
            authorised = True
        else:
            authorised = (
                request.state == RejectState.DISPATCHING
                and request.dispatch_attempt_id == attempt_id
            )
        return _view(session, request), authorised


def record_dispatch_result(
    database: Database,
    *,
    source_event_id: uuid.UUID,
    attempt_id: uuid.UUID,
    outcome: RejectState,
    station_id: uuid.UUID | None = None,
) -> RejectRequestView:
    """Records what the client reports for its attempt. Safe to repeat with the same outcome."""
    if outcome not in DISPATCH_OUTCOMES:
        raise ValueError("outcome must be DISPATCHED, DISPATCH_FAILED or UNCERTAIN")
    with database.transaction() as session:
        request = _locked(session, source_event_id, station_id)
        if request.state == RejectState.PENDING:
            raise DispatchNotStartedError()
        if request.dispatch_attempt_id != attempt_id:
            raise DispatchAttemptMismatchError()
        if request.state == RejectState.DISPATCHING:
            request.state = outcome.value
            request.dispatch_result_at = func.now()
            session.flush()
            session.refresh(request)
        elif request.state != outcome:
            # A recorded outcome is never replaced, not even by a "better" one.
            raise DispatchResultConflictError()
        return _view(session, request)
