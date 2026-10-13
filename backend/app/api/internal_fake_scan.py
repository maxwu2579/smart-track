"""Internal, Fake-only endpoint for recording synthetic scan observations (Phase 1.1D).

Exists to exercise event idempotency and the global Barcode claim. It is not
the scan-submission API: nothing here evaluates a scan, produces PASS or RED, or
creates a Reject request, and no camera or PLC is involved.

It has no authentication. Three things stand in for it:

- the router is mounted only when `internal_fake_scan_enabled` is true, which is
  off by default and is a configuration error in `production` (app.config);
- it is never mounted when the environment is `production` (app.main);
- every route requires a loopback connection (`require_loopback_connection`).

A Barcode that occupies a key stays there permanently. Use this only with a
development or test database.
"""

import logging
import uuid
from datetime import datetime
from decimal import Decimal
from typing import Any

from fastapi import APIRouter, Depends, FastAPI, Request, Response
from fastapi.responses import JSONResponse
from pydantic import BaseModel, ConfigDict, StrictInt, StrictStr, field_validator

from app.api.dependencies import get_database, require_loopback_connection
from app.api.errors import ErrorResponse, error_response
from app.application import scan_observations as use_cases
from app.domain.scan_observation import BarcodeClaim, ScanObservation
from app.infrastructure.database import Database, DatabaseCommitOutcomeUnknownError

logger = logging.getLogger("smarttrack.api.internal_fake_scan")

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


class ScanObservationCreate(BaseModel):
    # Unknown fields are refused, and a validation error never quotes the input.
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)

    # Every field but the Batch is required. Nothing has a default: no Product
    # is assumed and no measurement is filled in.
    source_event_id: uuid.UUID
    product_id: uuid.UUID
    batch_id: uuid.UUID | None = None
    # The OCR text exactly as received. The empty string is a valid empty read.
    barcode: StrictStr
    camera_score: Decimal
    camera_count: StrictInt

    @field_validator("camera_score", mode="before")
    @classmethod
    def _reject_boolean(cls, value: object) -> object:
        if isinstance(value, bool):
            raise ValueError("must be a decimal number")
        return value


class ScanObservationReceipt(BaseModel):
    """The receipt of an event. It carries no scan result: none exists in Phase 1.1D."""

    model_config = ConfigDict(from_attributes=True)

    source_event_id: uuid.UUID
    barcode_claim: BarcodeClaim
    product_id: uuid.UUID
    profile_version_id: uuid.UUID
    batch_id: uuid.UUID | None
    recorded_at: datetime
    replayed: bool


@router.post(
    "/scan-observations",
    response_model=ScanObservationReceipt,
    responses={
        201: {"model": ScanObservationReceipt},
        **_NOT_FOUND,
        **_CONFLICT,
        **_UNAVAILABLE,
    },
)
def record_scan_observation(
    body: ScanObservationCreate, response: Response, database: Database = Depends(get_database)
) -> Any:
    # Safe to repeat: 201 when the event is new, 200 with the original receipt
    # when it was recorded before.
    observation = ScanObservation.create(**body.model_dump())
    try:
        recorded = use_cases.record_observation(database, observation)
    except DatabaseCommitOutcomeUnknownError as exc:
        logger.error(
            "Database commit outcome is unknown",
            exc_info=exc,
            extra={
                "fields": {
                    "error_code": "commit_outcome_unknown",
                    "source_event_id": str(observation.source_event_id),
                }
            },
        )
        return error_response(
            500,
            "It is not known whether the observation was recorded. Send the same event again"
            " with the same source_event_id and the same content; do not use a new ID.",
            error_code="commit_outcome_unknown",
        )
    if not recorded.replayed:
        response.status_code = 201
        # The Barcode itself is never logged.
        logger.info(
            "Scan observation recorded",
            extra={
                "fields": {
                    "source_event_id": str(recorded.source_event_id),
                    "barcode_claim": recorded.barcode_claim.value,
                }
            },
        )
    return recorded


@router.get(
    "/scan-observations/{source_event_id}",
    response_model=ScanObservationReceipt,
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def get_scan_observation_receipt(
    source_event_id: uuid.UUID, database: Database = Depends(get_database)
) -> Any:
    # 404 means "not recorded now". After an unknown commit outcome that does
    # not prove the event was never committed; send the event again instead.
    return use_cases.get_receipt(database, source_event_id)


# --- errors ----------------------------------------------------------------

# Exception type -> (HTTP status, error code or None for the standard one).
_ERRORS: dict[type[use_cases.ScanObservationError], tuple[int, str | None]] = {
    use_cases.IdempotencyConflictError: (409, "idempotency_conflict"),
    use_cases.ProductContextNotUsableError: (409, "product_context_not_usable"),
    use_cases.EventReceiptNotFoundError: (404, None),
}


async def _scan_observation_error_handler(request: Request, exc: Exception) -> JSONResponse:
    status_code, error_code = _ERRORS[type(exc)]  # type: ignore[index]
    return error_response(status_code, str(exc), error_code=error_code)


def register_internal_fake_scan_error_handlers(app: FastAPI) -> None:
    for error_type in _ERRORS:
        app.add_exception_handler(error_type, _scan_observation_error_handler)
