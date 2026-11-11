"""Batch endpoints: create, read, list, and associate Products.

Add and read only. There is no update, no close or reopen, no removal of an
association and no delete: those rules are not decided yet (P-12, P-13).

Like the product configuration endpoints these have no authentication, so the
same two restrictions apply: the router is not mounted when the environment is
`production` (see `app.main`), and every route requires a loopback connection.
"""

import logging
import uuid
from datetime import datetime
from typing import Any

from fastapi import APIRouter, Depends, FastAPI, Request, Response
from fastapi.responses import JSONResponse
from pydantic import BaseModel, ConfigDict, StrictStr

from app.api.dependencies import get_database, require_loopback_connection
from app.api.errors import ErrorResponse, error_response
from app.api.product_configuration import ProductResponse
from app.application import batches as use_cases
from app.infrastructure.database import Database

logger = logging.getLogger("smarttrack.api.batches")

# The loopback check runs first, before the body is validated or the database
# is touched, for every route of this router.
router = APIRouter(
    tags=["batches"],
    dependencies=[Depends(require_loopback_connection)],
    responses={403: {"model": ErrorResponse}},
)

_NOT_FOUND = {404: {"model": ErrorResponse}}
_CONFLICT = {409: {"model": ErrorResponse}}
_UNAVAILABLE = {503: {"model": ErrorResponse}}


class BatchCreate(BaseModel):
    # Unknown fields are refused, and a validation error never quotes the input.
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)

    code: StrictStr


class BatchResponse(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    id: uuid.UUID
    factory_id: uuid.UUID
    code: str
    created_at: datetime


class BatchProductResponse(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    batch_id: uuid.UUID
    product_id: uuid.UUID
    created_at: datetime


@router.post(
    "/factories/{factory_id}/batches",
    response_model=BatchResponse,
    status_code=201,
    responses={**_NOT_FOUND, **_CONFLICT, **_UNAVAILABLE},
)
def create_batch(
    factory_id: uuid.UUID, body: BatchCreate, database: Database = Depends(get_database)
) -> Any:
    batch = use_cases.create_batch(database, factory_id=factory_id, code=body.code)
    logger.info("Batch created", extra={"fields": {"batch_id": str(batch.id)}})
    return batch


@router.get(
    "/factories/{factory_id}/batches",
    response_model=list[BatchResponse],
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def list_batches(factory_id: uuid.UUID, database: Database = Depends(get_database)) -> Any:
    return use_cases.list_batches(database, factory_id)


@router.get(
    "/batches/{batch_id}",
    response_model=BatchResponse,
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def get_batch(batch_id: uuid.UUID, database: Database = Depends(get_database)) -> Any:
    return use_cases.get_batch(database, batch_id)


@router.put(
    "/batches/{batch_id}/products/{product_id}",
    response_model=BatchProductResponse,
    responses={201: {"model": BatchProductResponse}, **_NOT_FOUND, **_CONFLICT, **_UNAVAILABLE},
)
def add_product_to_batch(
    batch_id: uuid.UUID,
    product_id: uuid.UUID,
    response: Response,
    database: Database = Depends(get_database),
) -> Any:
    # Safe to repeat: 201 when the association is new, 200 when it already existed.
    association, created = use_cases.add_product_to_batch(
        database, batch_id=batch_id, product_id=product_id
    )
    if created:
        response.status_code = 201
        logger.info(
            "Product associated with batch",
            extra={"fields": {"batch_id": str(batch_id), "product_id": str(product_id)}},
        )
    return association


@router.get(
    "/batches/{batch_id}/products",
    response_model=list[ProductResponse],
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def list_batch_products(batch_id: uuid.UUID, database: Database = Depends(get_database)) -> Any:
    return use_cases.list_batch_products(database, batch_id)


class BatchFieldResponse(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    source: str
    name_key: str
    display_name: str
    ordinal: int
    first_seen_at: datetime


class BatchFieldsResponse(BaseModel):
    """The extra-field columns of a Batch (Phase 1.1G-M1), in display order.

    `column_set_version` is the highest ordinal listed (null when there is none):
    a later page or export can be pinned to exactly these columns.
    """

    items: list[BatchFieldResponse]
    column_set_version: int | None


@router.get(
    "/batches/{batch_id}/fields",
    response_model=BatchFieldsResponse,
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def list_batch_fields(batch_id: uuid.UUID, database: Database = Depends(get_database)) -> Any:
    items = use_cases.list_batch_fields(database, batch_id)
    return {
        "items": [BatchFieldResponse.model_validate(item) for item in items],
        "column_set_version": max((item.ordinal for item in items), default=None),
    }


@router.get(
    "/products/{product_id}/batches",
    response_model=list[BatchResponse],
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def list_product_batches(product_id: uuid.UUID, database: Database = Depends(get_database)) -> Any:
    return use_cases.list_product_batches(database, product_id)


# --- errors ----------------------------------------------------------------

class CartonBatch(BaseModel):
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)

    batch_code: StrictStr


class CartonBatchResponse(BatchResponse):
    created: bool


@router.post(
    "/products/{product_id}/carton-batch",
    response_model=CartonBatchResponse,
    responses={**_NOT_FOUND, **_CONFLICT, **_UNAVAILABLE},
)
def batch_for_carton(product_id: uuid.UUID, body: CartonBatch, request: Request,
                     database: Database = Depends(get_database)) -> Any:
    """The Batch of a scanned carton for this Product, created when missing (any signed-in user)."""
    batch, created = use_cases.batch_for_carton(
        database, product_id=product_id, batch_code=body.batch_code,
        actor=getattr(request.state, "user", None), station=getattr(request.state, "station", None))
    if created:
        logger.info("Batch created from a carton scan", extra={"fields": {"batch_id": str(batch.id)}})
    return CartonBatchResponse(id=batch.id, factory_id=batch.factory_id, code=batch.code,
                               created_at=batch.created_at, created=created)


# Exception type -> (HTTP status, error code or None for the standard one).
_ERRORS: dict[type[use_cases.BatchError], tuple[int, str | None]] = {
    use_cases.BatchNotFoundError: (404, None),
    use_cases.ProductFactoryMismatchError: (409, "product_factory_mismatch"),
    use_cases.BatchProductMismatchError: (409, "batch_product_mismatch"),
    use_cases.InvalidCartonBatchError: (422, "invalid_carton_batch"),
}


async def _batch_error_handler(request: Request, exc: Exception) -> JSONResponse:
    status_code, error_code = _ERRORS[type(exc)]  # type: ignore[index]
    return error_response(status_code, str(exc), error_code=error_code)


def register_batch_error_handlers(app: FastAPI) -> None:
    for error_type in _ERRORS:
        app.add_exception_handler(error_type, _batch_error_handler)
