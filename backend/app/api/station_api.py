"""The station API: scanning, History setting (read) and Reject dispatch (revision 0009).

The production counterpart of the internal Fake scanning endpoints, with the same
application services, request and response models and error codes, and these
differences:

- every route requires an authenticated station (app.api.station_auth);
- a scan event is recorded for the calling station and its Factory: a Product of
  another Factory is not found, and an event ID already recorded by another
  station (or without a station) is a conflict whose outcome is never returned;
- an event, its Reject Request, its dispatch start and its result are visible to
  and changeable by the station that submitted the event only; the warnings list
  holds that station's requests only;
- a scan event names its source. A synthetic one (FAKE) is refused unless this
  backend was started for Fake acceptance (`synthetic_scans_allowed`), so a
  production database never receives a synthetic scan;
- the History setting is read only here; changing it is a management command.
"""

import logging
import uuid
from typing import Any, Literal

from fastapi import APIRouter, Depends, Query, Request, Response

from app.api.dependencies import get_database
from app.api.errors import ErrorResponse, error_response
from app.api.internal_fake_scan_events import (
    DispatchResult,
    DispatchStart,
    DispatchStartResponse,
    HistorySettingResponse,
    RejectRequestResponse,
    RejectWarningsPage,
    ScanEventCreate,
    ScanEventResponse,
)
from app.api.station_auth import require_station
from app.application import accounts, history_setting, reject_dispatch, scan_events
from app.application.stations import StationContext
from app.domain.scan_event import RejectState, ScanEvent
from app.infrastructure.database import Database, DatabaseCommitOutcomeUnknownError

logger = logging.getLogger("smarttrack.api.station")

router = APIRouter(
    tags=["station"],
    responses={401: {"model": ErrorResponse}, 403: {"model": ErrorResponse}},
)

_NOT_FOUND = {404: {"model": ErrorResponse}}
_CONFLICT = {409: {"model": ErrorResponse}}
_UNAVAILABLE = {503: {"model": ErrorResponse}}


class StationScanEventCreate(ScanEventCreate):
    # CAMERA: read by a real camera. FAKE: produced by the FakeCamera or the test bench.
    # Not part of the event's fingerprint: it decides only whether the event is accepted.
    scan_source: Literal["CAMERA", "FAKE"]


@router.post(
    "/scan-events",
    response_model=ScanEventResponse,
    responses={201: {"model": ScanEventResponse}, **_NOT_FOUND, **_CONFLICT, **_UNAVAILABLE},
)
def process_scan_event(
    body: StationScanEventCreate,
    request: Request,
    response: Response,
    station: StationContext = Depends(require_station),
    database: Database = Depends(get_database),
) -> Any:
    if body.scan_source == "FAKE" and not request.app.state.settings.synthetic_scans_allowed:
        logger.warning(
            "Synthetic scan refused",
            extra={"fields": {"error_code": "synthetic_scan_refused", "station_id": str(station.station_id)}},
        )
        return error_response(
            403,
            "This backend records real scans only. A FakeCamera or test-bench scan was refused; nothing was recorded.",
            error_code="synthetic_scan_refused",
        )
    event = ScanEvent.create(**body.model_dump(exclude={"scan_source", "carton_extra"}))
    operator = accounts.optional_scan_operator(database, request.headers.get("X-SmartTrack-Session"), station)
    try:
        processed = scan_events.process_scan_event(
            database, event, station_id=station.station_id, factory_id=station.factory_id, operator=operator,
            carton_extra=body.carton_extra,
        )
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
                    "station_id": str(station.station_id),
                    "scan_source": body.scan_source,
                    "result": processed.result.value,
                    "reasons": [reason.value for reason in processed.reasons],
                    "history_recorded": processed.history_recorded,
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
def get_scan_event(
    source_event_id: uuid.UUID,
    station: StationContext = Depends(require_station),
    database: Database = Depends(get_database),
) -> Any:
    return scan_events.get_scan_event(database, source_event_id, station_id=station.station_id)


@router.get(
    "/history-setting",
    response_model=HistorySettingResponse,
    responses=_UNAVAILABLE,
    dependencies=[Depends(require_station)],
)
def get_history_setting(database: Database = Depends(get_database)) -> Any:
    return history_setting.get_history_setting(database)


# Declared before the parameterised routes so that "warnings" is not read as an ID.
@router.get("/reject-requests/warnings", response_model=RejectWarningsPage, responses=_UNAVAILABLE)
def list_reject_request_warnings(
    limit: int = Query(
        default=reject_dispatch.WARNINGS_PAGE_SIZE_DEFAULT,
        ge=1,
        le=reject_dispatch.WARNINGS_PAGE_SIZE_MAX,
    ),
    cursor: str | None = Query(default=None, min_length=1, max_length=200),
    station: StationContext = Depends(require_station),
    database: Database = Depends(get_database),
) -> Any:
    return reject_dispatch.list_warnings(database, limit=limit, cursor=cursor, station_id=station.station_id)


@router.get(
    "/reject-requests/{source_event_id}",
    response_model=RejectRequestResponse,
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def get_reject_request(
    source_event_id: uuid.UUID,
    station: StationContext = Depends(require_station),
    database: Database = Depends(get_database),
) -> Any:
    return reject_dispatch.get_reject_request(database, source_event_id, station_id=station.station_id)


@router.post(
    "/reject-requests/{source_event_id}/dispatch-start",
    response_model=DispatchStartResponse,
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def start_dispatch(
    source_event_id: uuid.UUID,
    body: DispatchStart,
    station: StationContext = Depends(require_station),
    database: Database = Depends(get_database),
) -> Any:
    request, authorised = reject_dispatch.start_dispatch(
        database, source_event_id=source_event_id, attempt_id=body.attempt_id, station_id=station.station_id
    )
    logger.info(
        "Reject dispatch start requested",
        extra={
            "fields": {
                "source_event_id": str(source_event_id),
                "station_id": str(station.station_id),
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
    source_event_id: uuid.UUID,
    body: DispatchResult,
    station: StationContext = Depends(require_station),
    database: Database = Depends(get_database),
) -> Any:
    request = reject_dispatch.record_dispatch_result(
        database,
        source_event_id=source_event_id,
        attempt_id=body.attempt_id,
        outcome=RejectState(body.outcome),
        station_id=station.station_id,
    )
    logger.info(
        "Reject dispatch result recorded",
        extra={
            "fields": {
                "source_event_id": str(source_event_id),
                "station_id": str(station.station_id),
                "state": request.state.value,
            }
        },
    )
    return request
