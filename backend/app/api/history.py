"""History query endpoint (Phase 1.1G-M3-1): `GET /api/v1/history/scans`.

Read only. Like the configuration and Batch endpoints it has no authentication
yet, so the same two restrictions apply: the router is not mounted when the
environment is `production` (see `app.main`), and every route requires a
loopback connection, checked before anything else.

Query parameters are strict: an unknown or repeated parameter is refused (a
mistyped filter must never widen the result silently). A rejected value is
never quoted back.
"""

import uuid
from datetime import datetime
from typing import Any, Literal

from fastapi import APIRouter, Depends, FastAPI, Query, Request
from fastapi.responses import JSONResponse
from pydantic import BaseModel, ConfigDict

from app.api.dependencies import get_database, require_loopback_connection
from app.api.errors import ErrorDetail, ErrorResponse, error_response
from app.application import history
from app.domain.scan_event import RedReason, RejectState, ScanResult
from app.infrastructure.database import Database

router = APIRouter(
    tags=["history"],
    dependencies=[Depends(require_loopback_connection)],
    responses={403: {"model": ErrorResponse}},
)

_ALLOWED_PARAMETERS = frozenset(
    {"batch_id", "product_id", "recorded_from", "recorded_to", "barcode", "result", "reason", "limit", "cursor"}
)


class _Response(BaseModel):
    model_config = ConfigDict(from_attributes=True)


class HistoryColumnResponse(_Response):
    """A per-field column of a Batch view, pinned for the whole page sequence."""

    source: Literal["CAMERA", "FIXED"]
    name_key: str
    display_name: str
    ordinal: int


class ColumnValueResponse(_Response):
    # False: the scan recorded no value for this column. Never a guessed or current value.
    present: bool
    value: str | None


class SourcedFieldResponse(_Response):
    source: Literal["CAMERA", "FIXED"]
    name: str
    value: str


class CameraFieldResponse(_Response):
    position: int
    name: str
    value: str


class CameraFieldIssueResponse(_Response):
    position: int
    name: str | None
    code: str


class FixedFieldResponse(_Response):
    name: str
    value: str
    scope: Literal["FACTORY", "PRODUCT", "BATCH"]
    custom_field_id: uuid.UUID
    version: int


class HistoryScanResponse(_Response):
    """One recorded scan. Every value is the scan's own record, never recomputed."""

    source_event_id: uuid.UUID
    # UTC. Full stored precision; presentation (yyyy-MM-dd HH:mm:ss.fff, "(UTC)") is the viewer's.
    recorded_at: datetime
    captured_at: datetime
    factory_id: uuid.UUID
    factory_code: str
    product_id: uuid.UUID
    product_code: str
    product_name: str
    batch_id: uuid.UUID | None
    batch_code: str | None
    # Exactly as stored; empty for a NO_READ.
    barcode: str
    # Text, scale as stored: "85.50" stays "85.50".
    camera_score: str
    camera_count: int
    result: ScanResult
    reasons: list[RedReason]
    # Null when the scan has no Reject Request. No state means a confirmed physical rejection.
    reject_request_state: RejectState | None
    # The profile version this scan was evaluated with (the receipt's), and its limits.
    profile_version_id: uuid.UUID
    profile_version_number: int
    score_threshold: str
    expected_camera_count: int
    # The immutable snapshots, as recorded. Empty when the scan recorded none.
    camera_fields: list[CameraFieldResponse]
    camera_field_issues: list[CameraFieldIssueResponse]
    fixed_fields: list[FixedFieldResponse]
    # Aligned with the page's `columns` (empty without a Batch filter).
    column_values: list[ColumnValueResponse]
    # Batch view: values not among the pinned columns. Without a Batch filter: every value.
    other_fields: list[SourcedFieldResponse]


class HistoryPageResponse(_Response):
    """One page of recorded scans, newest first (recorded time, then event ID)."""

    view: Literal["BATCH", "ALL"]
    columns: list[HistoryColumnResponse]
    # The highest catalogue ordinal the columns are pinned to; null without a Batch or columns.
    column_set_version: int | None
    items: list[HistoryScanResponse]
    has_more: bool
    # Pass it back, with the same filters, for the next (older) page. Null when has_more is false.
    next_cursor: str | None


def _strict_parameters(request: Request) -> None:
    seen: set[str] = set()
    for key, _ in request.query_params.multi_items():
        if key not in _ALLOWED_PARAMETERS:
            raise history.InvalidHistoryQueryError("query", "contains an unknown parameter")
        if key in seen:
            raise history.InvalidHistoryQueryError(key, "must not be repeated")
        seen.add(key)


@router.get(
    "/history/scans",
    response_model=HistoryPageResponse,
    responses={404: {"model": ErrorResponse}, 409: {"model": ErrorResponse}, 503: {"model": ErrorResponse}},
    dependencies=[Depends(_strict_parameters)],
)
def list_history_scans(
    batch_id: uuid.UUID | None = Query(default=None),
    product_id: uuid.UUID | None = Query(default=None),
    recorded_from: datetime | None = Query(default=None),
    recorded_to: datetime | None = Query(default=None),
    barcode: str | None = Query(default=None, min_length=1, max_length=history.BARCODE_MAX_LENGTH),
    result: ScanResult | None = Query(default=None),
    reason: RedReason | None = Query(default=None),
    limit: int = Query(default=history.PAGE_SIZE_DEFAULT, ge=1, le=history.PAGE_SIZE_MAX),
    cursor: str | None = Query(default=None, min_length=1, max_length=history.CURSOR_MAX_LENGTH),
    database: Database = Depends(get_database),
) -> Any:
    return history.list_history(
        database,
        history.HistoryFilters(
            batch_id=batch_id,
            product_id=product_id,
            recorded_from=recorded_from,
            recorded_to=recorded_to,
            barcode=barcode,
            result=result,
            reason=reason,
        ),
        limit=limit,
        cursor=cursor,
    )


async def _invalid_query_handler(request: Request, exc: Exception) -> JSONResponse:
    assert isinstance(exc, history.InvalidHistoryQueryError)
    return error_response(
        422,
        "Request validation failed.",
        [ErrorDetail(field=f"query.{exc.field}", message=exc.message)],
        error_code="validation_error",
    )


async def _columns_changed_handler(request: Request, exc: Exception) -> JSONResponse:
    return error_response(409, str(exc), error_code="history_columns_changed")


def register_history_error_handlers(app: FastAPI) -> None:
    app.add_exception_handler(history.InvalidHistoryQueryError, _invalid_query_handler)
    app.add_exception_handler(history.HistoryColumnsChangedError, _columns_changed_handler)
