"""Internal, Fake-only endpoints of the scanning slice (Phase 1.1E).

Scan events, the History setting and the dispatch state of Reject Requests, for
the internal Fake MVP only. No camera or PLC is involved: the backend calls no
device, and FakePLC lives in the client.

No authentication. The same three protections as the Phase 1.1D endpoints
(app.api.internal_fake_scan) apply, because this router is mounted together
with that one and nowhere else:

- mounted only when `internal_fake_scan_enabled` is true, which is off by default
  and is a configuration error in `production` (app.config);
- never mounted when the environment is `production` (app.main);
- every route requires a loopback connection (`require_loopback_connection`).

Every Barcode that occupies a key stays there permanently. Use this only with a
development or test database.
"""

import logging
import uuid
from datetime import datetime
from decimal import Decimal
from typing import Any, Literal

from fastapi import APIRouter, Depends, FastAPI, Query, Request, Response
from fastapi.responses import JSONResponse
from pydantic import (
    AwareDatetime,
    BaseModel,
    ConfigDict,
    Field,
    StrictBool,
    StrictInt,
    StrictStr,
    field_validator,
)

from app.api.dependencies import get_database, require_loopback_connection
from app.api.errors import ErrorDetail, ErrorResponse, error_response
from app.application import accounts, history_setting, reject_dispatch, scan_events
from app.domain.scan_event import RedReason, RejectState, ScanEvent, ScanResult
from app.domain.scan_observation import BarcodeClaim
from app.infrastructure.database import Database, DatabaseCommitOutcomeUnknownError

logger = logging.getLogger("smarttrack.api.internal_fake_scan_events")

# The loopback check runs first, before the body is validated or the database
# is touched, for every route of this router.
router = APIRouter(
    prefix="/internal/fake",
    tags=["internal fake scan"],
    dependencies=[Depends(require_loopback_connection)],
    responses={403: {"model": ErrorResponse}},
)

_NOT_FOUND = {404: {"model": ErrorResponse}}
_CONFLICT = {409: {"model": ErrorResponse}}
_UNAVAILABLE = {503: {"model": ErrorResponse}}


class _Request(BaseModel):
    # Unknown fields are refused, and a validation error never quotes the input.
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)


class _Response(BaseModel):
    model_config = ConfigDict(from_attributes=True)


# --- scan events -----------------------------------------------------------


class CameraFieldItem(_Request):
    """An accepted extra Camera field (Phase 1.1G-M1): traceability text, never evaluated."""

    position: StrictInt
    name: StrictStr
    value: StrictStr


class CameraFieldIssueItem(_Request):
    """A segment the client could not use as a field: never its value (Phase 1.1G-M1)."""

    position: StrictInt
    # Present (possibly null): null when the segment had no safe name.
    name: StrictStr | None
    code: StrictStr


class ScanEventCreate(_Request):
    # Every field but the Batch is required. Nothing has a default: no Product
    # is assumed, no measurement is filled in and no result can be supplied.
    source_event_id: uuid.UUID
    product_id: uuid.UUID
    batch_id: uuid.UUID | None = None
    # The OCR text exactly as received. The empty string is a valid empty read.
    barcode: StrictStr
    camera_score: Decimal
    camera_count: StrictInt
    # Must carry a UTC offset.
    captured_at: AwareDatetime
    # Optional (Phase 1.1G-M1). Absent, null and [] all mean "none": such an
    # event keeps the version-2 fingerprint of Phase 1.1F exactly. The full
    # contract (positions, names, codes, limits) is app.domain.camera_fields.
    camera_fields: list[CameraFieldItem] | None = Field(default=None, max_length=32)
    camera_field_issues: list[CameraFieldIssueItem] | None = Field(default=None, max_length=32)
    # The last 7 digits of the 20-digit carton barcode the Batch was selected with, when it was (Leschaco).
    # Scan-time context like the operator: stored with the History row, not part of the fingerprint.
    carton_extra: StrictStr | None = Field(default=None, pattern=r"^[0-9]{7}$")

    @field_validator("camera_score", mode="before")
    @classmethod
    def _reject_boolean(cls, value: object) -> object:
        if isinstance(value, bool):
            raise ValueError("must be a decimal number")
        return value


class RejectRequestResponse(_Response):
    """A logical Reject Request. No state means the product was physically rejected."""

    source_event_id: uuid.UUID
    barcode: str
    reasons: list[RedReason]
    state: RejectState
    warning: Literal["NOT_DISPATCHED", "OUTCOME_UNCERTAIN", "DISPATCH_FAILED"] | None
    dispatch_attempt_id: uuid.UUID | None
    dispatch_started_at: datetime | None
    dispatch_result_at: datetime | None
    created_at: datetime


class ScanEventResponse(_Response):
    source_event_id: uuid.UUID
    result: ScanResult
    reasons: list[RedReason]
    barcode_claim: BarcodeClaim
    product_id: uuid.UUID
    batch_id: uuid.UUID | None
    profile_version_id: uuid.UUID
    # The limits of that profile version: what the scan was compared against.
    min_camera_score: Decimal
    expected_camera_count: int
    history_recorded: bool
    reject_request: RejectRequestResponse | None
    recorded_at: datetime
    replayed: bool
    # Phase 1.1G-M1. True exactly when history_recorded: the lists below are
    # what was stored with the History row. Null with History OFF (D6) and
    # when the event carried none; a replay returns the same.
    traceability_recorded: bool
    camera_fields: list["CameraFieldView"] | None
    camera_field_issues: list["CameraFieldIssueView"] | None
    # Accepted names that are not columns of the Batch: its catalogue is full.
    uncatalogued_field_names: list[str]
    # Phase 1.1G-M2. The stored snapshot of the operator fixed fields, a
    # separate namespace from camera_fields (D8). Null with History OFF (D16) or
    # when none applied; a replay returns the stored snapshot, never a new one.
    fixed_fields: list["FixedFieldView"] | None
    uncatalogued_fixed_field_names: list[str]


class FixedFieldView(BaseModel):
    name: str
    value: str
    scope: str
    custom_field_id: uuid.UUID
    version: int


class CameraFieldView(BaseModel):
    position: int
    name: str
    value: str


class CameraFieldIssueView(BaseModel):
    position: int
    name: str | None
    code: str


ScanEventResponse.model_rebuild()


@router.post(
    "/scan-events",
    response_model=ScanEventResponse,
    responses={201: {"model": ScanEventResponse}, **_NOT_FOUND, **_CONFLICT, **_UNAVAILABLE},
)
def process_scan_event(
    body: ScanEventCreate, response: Response, request: Request, database: Database = Depends(get_database)
) -> Any:
    # Safe to repeat: 201 when the event is new, 200 with the original outcome
    # when it was recorded before.
    event = ScanEvent.create(**body.model_dump(exclude={"carton_extra"}))
    operator = accounts.optional_scan_operator(database, request.headers.get("X-SmartTrack-Session"))
    try:
        processed = scan_events.process_scan_event(database, event, operator=operator, carton_extra=body.carton_extra)
    except DatabaseCommitOutcomeUnknownError as exc:
        logger.error(
            "Database commit outcome is unknown",
            exc_info=exc,
            extra={
                "fields": {
                    "error_code": "commit_outcome_unknown",
                    "source_event_id": str(event.observation.source_event_id),
                }
            },
        )
        # Not a failure and not a result: nothing may be shown as PASS, and no
        # Reject Request may be dispatched, until the same event is confirmed.
        return error_response(
            500,
            "It is not known whether the scan event was recorded. Send the same event again"
            " with the same source_event_id and the same content; do not use a new ID.",
            error_code="commit_outcome_unknown",
        )
    if not processed.replayed:
        response.status_code = 201
        # The Barcode itself is never logged.
        logger.info(
            "Scan event recorded",
            extra={
                "fields": {
                    "source_event_id": str(processed.source_event_id),
                    "result": processed.result.value,
                    "reasons": [reason.value for reason in processed.reasons],
                    "history_recorded": processed.history_recorded,
                    # Counts only: no Camera field name, value or line is ever logged (D13).
                    "camera_field_count": len(event.camera_fields),
                    "camera_field_issue_count": len(event.camera_field_issues),
                }
            },
        )
    return processed


@router.get(
    "/scan-events/{source_event_id}",
    response_model=ScanEventResponse,
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def get_scan_event(source_event_id: uuid.UUID, database: Database = Depends(get_database)) -> Any:
    # 404 means "not recorded now". After an unknown commit outcome that does
    # not prove the event was never committed; send the event again instead.
    return scan_events.get_scan_event(database, source_event_id)


# --- History setting -------------------------------------------------------


class HistorySettingUpdate(_Request):
    enabled: StrictBool


class HistorySettingResponse(_Response):
    enabled: bool
    # Null while the default (on) applies and nothing was ever recorded.
    changed_at: datetime | None


@router.get("/history-setting", response_model=HistorySettingResponse, responses=_UNAVAILABLE)
def get_history_setting(database: Database = Depends(get_database)) -> Any:
    return history_setting.get_history_setting(database)


@router.put("/history-setting", response_model=HistorySettingResponse, responses=_UNAVAILABLE)
def set_history_setting(
    body: HistorySettingUpdate, database: Database = Depends(get_database)
) -> Any:
    setting = history_setting.set_history_setting(database, enabled=body.enabled)
    logger.info("History setting requested", extra={"fields": {"enabled": setting.enabled}})
    return setting


# --- Reject Request dispatch state -----------------------------------------


class DispatchStart(_Request):
    # Generated by the client, once per attempt.
    attempt_id: uuid.UUID


class DispatchStartResponse(BaseModel):
    # True only for the one attempt this request accepted. The client calls the
    # driver at most once per attempt, and only after receiving true.
    authorised: bool
    reject_request: RejectRequestResponse


class DispatchResult(_Request):
    attempt_id: uuid.UUID
    outcome: Literal["DISPATCHED", "DISPATCH_FAILED", "UNCERTAIN"]


class RejectWarningsPage(_Response):
    """One page of the Reject Requests that are not DISPATCHED, newest first.

    Never the whole backlog unless `has_more` is false: `total_count` says how
    many warnings exist, and `next_cursor` reads the next (older) page.
    """

    items: list[RejectRequestResponse]
    total_count: int
    has_more: bool
    next_cursor: str | None


# Declared before the parameterised routes so that "warnings" is not read as an ID.
@router.get(
    "/reject-requests/warnings",
    response_model=RejectWarningsPage,
    responses=_UNAVAILABLE,
)
def list_reject_request_warnings(
    limit: int = Query(
        default=reject_dispatch.WARNINGS_PAGE_SIZE_DEFAULT,
        ge=1,
        le=reject_dispatch.WARNINGS_PAGE_SIZE_MAX,
    ),
    cursor: str | None = Query(default=None, min_length=1, max_length=200),
    database: Database = Depends(get_database),
) -> Any:
    # Requests that are not DISPATCHED. Nothing here dispatches or resends them.
    return reject_dispatch.list_warnings(database, limit=limit, cursor=cursor)


@router.get(
    "/reject-requests/{source_event_id}",
    response_model=RejectRequestResponse,
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def get_reject_request(
    source_event_id: uuid.UUID, database: Database = Depends(get_database)
) -> Any:
    return reject_dispatch.get_reject_request(database, source_event_id)


@router.post(
    "/reject-requests/{source_event_id}/dispatch-start",
    response_model=DispatchStartResponse,
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def start_dispatch(
    source_event_id: uuid.UUID, body: DispatchStart, database: Database = Depends(get_database)
) -> Any:
    request, authorised = reject_dispatch.start_dispatch(
        database, source_event_id=source_event_id, attempt_id=body.attempt_id
    )
    logger.info(
        "Reject dispatch start requested",
        extra={
            "fields": {
                "source_event_id": str(source_event_id),
                "authorised": authorised,
                "state": request.state.value,
            }
        },
    )
    return {"authorised": authorised, "reject_request": request}


@router.post(
    "/reject-requests/{source_event_id}/dispatch-result",
    response_model=RejectRequestResponse,
    responses={**_NOT_FOUND, **_CONFLICT, **_UNAVAILABLE},
)
def record_dispatch_result(
    source_event_id: uuid.UUID, body: DispatchResult, database: Database = Depends(get_database)
) -> Any:
    request = reject_dispatch.record_dispatch_result(
        database,
        source_event_id=source_event_id,
        attempt_id=body.attempt_id,
        outcome=RejectState(body.outcome),
    )
    logger.info(
        "Reject dispatch result recorded",
        extra={"fields": {"source_event_id": str(source_event_id), "state": request.state.value}},
    )
    return request


# --- errors ----------------------------------------------------------------

# Exception type -> (HTTP status, error code or None for the standard one).
_ERRORS: dict[type[Exception], tuple[int, str | None]] = {
    scan_events.ScanEventNotFoundError: (404, None),
    reject_dispatch.RejectRequestNotFoundError: (404, None),
    reject_dispatch.DispatchNotStartedError: (409, "dispatch_not_started"),
    reject_dispatch.DispatchAttemptMismatchError: (409, "dispatch_attempt_mismatch"),
    reject_dispatch.DispatchResultConflictError: (409, "dispatch_result_conflict"),
}


async def _error_handler(request: Request, exc: Exception) -> JSONResponse:
    status_code, error_code = _ERRORS[type(exc)]
    return error_response(status_code, str(exc), error_code=error_code)


async def _invalid_page_handler(request: Request, exc: Exception) -> JSONResponse:
    assert isinstance(exc, reject_dispatch.InvalidWarningsPageError)
    # Same body as a request validation error; the rejected value is not echoed.
    return error_response(
        422,
        "Request validation failed.",
        [ErrorDetail(field=f"query.{exc.field}", message=exc.message)],
    )


def register_internal_fake_scan_event_error_handlers(app: FastAPI) -> None:
    for error_type in _ERRORS:
        app.add_exception_handler(error_type, _error_handler)
    app.add_exception_handler(reject_dispatch.InvalidWarningsPageError, _invalid_page_handler)
