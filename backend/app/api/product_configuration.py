"""Configuration endpoints: Factory, Product, Barcode Profile versions.

Create and read only. There is no update and no delete.

These endpoints have no authentication, because none exists before Phase 2.
Two things stand in for it until then:

- the router is not mounted when the environment is `production` (see
  `app.main`): unauthenticated configuration is not offered there at all;
- in development and test every route requires a loopback connection
  (`require_loopback_connection`), whatever address the server was bound to.
"""

import logging
import uuid
from datetime import datetime
from decimal import Decimal
from typing import Any

from fastapi import APIRouter, Depends, FastAPI, Request
from fastapi.responses import JSONResponse
from pydantic import BaseModel, ConfigDict, StrictInt, StrictStr, field_validator

from app.api.dependencies import get_database, get_factory_scope, require_loopback_connection
from app.api.errors import ErrorDetail, ErrorResponse, error_response
from app.application import product_configuration as use_cases
from app.domain.product_configuration import InvalidConfigurationValueError
from app.infrastructure.database import Database

logger = logging.getLogger("smarttrack.api.product_configuration")

# The loopback check runs first, before the body is validated or the database
# is touched, for every route of this router.
router = APIRouter(
    tags=["product configuration"],
    dependencies=[Depends(require_loopback_connection)],
    responses={403: {"model": ErrorResponse}},
)

_NOT_FOUND = {404: {"model": ErrorResponse}}
_UNAVAILABLE = {503: {"model": ErrorResponse}}


class _Request(BaseModel):
    # Unknown fields are refused, and a validation error never quotes the input.
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)


class FactoryCreate(_Request):
    code: StrictStr
    name: StrictStr


class ProductCreate(_Request):
    code: StrictStr
    name: StrictStr


class BarcodeProfileVersionCreate(_Request):
    # All three are required. None has a default: a profile is never completed
    # with a built-in threshold or count.
    min_camera_score: Decimal
    expected_camera_count: StrictInt
    barcode_format: dict[str, Any]

    @field_validator("min_camera_score", mode="before")
    @classmethod
    def _reject_boolean(cls, value: object) -> object:
        if isinstance(value, bool):
            raise ValueError("must be a decimal number")
        return value


class _Response(BaseModel):
    model_config = ConfigDict(from_attributes=True)


class FactoryResponse(_Response):
    id: uuid.UUID
    code: str
    name: str
    created_at: datetime


class ProductResponse(_Response):
    id: uuid.UUID
    factory_id: uuid.UUID
    code: str
    name: str
    created_at: datetime


class BarcodeProfileVersionResponse(_Response):
    id: uuid.UUID
    product_id: uuid.UUID
    version_number: int
    # Serialized as a string, so the configured value is returned exactly.
    min_camera_score: Decimal
    expected_camera_count: int
    barcode_format: dict[str, Any]
    created_at: datetime


# --- Factory ---------------------------------------------------------------


@router.post(
    "/factories",
    response_model=FactoryResponse,
    status_code=201,
    responses={409: {"model": ErrorResponse}, **_UNAVAILABLE},
)
def create_factory(body: FactoryCreate, database: Database = Depends(get_database)) -> Any:
    factory = use_cases.create_factory(database, code=body.code, name=body.name)
    logger.info("Factory created", extra={"fields": {"factory_id": str(factory.id)}})
    return factory


@router.get("/factories", response_model=list[FactoryResponse], responses=_UNAVAILABLE)
def list_factories(
    database: Database = Depends(get_database),
    factory_scope: uuid.UUID | None = Depends(get_factory_scope),
) -> Any:
    return use_cases.list_factories(database, factory_id=factory_scope)


@router.get(
    "/factories/{factory_id}",
    response_model=FactoryResponse,
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def get_factory(factory_id: uuid.UUID, database: Database = Depends(get_database)) -> Any:
    return use_cases.get_factory(database, factory_id)


# --- Product ---------------------------------------------------------------


@router.post(
    "/factories/{factory_id}/products",
    response_model=ProductResponse,
    status_code=201,
    responses={**_NOT_FOUND, 409: {"model": ErrorResponse}, **_UNAVAILABLE},
)
def create_product(
    factory_id: uuid.UUID, body: ProductCreate, database: Database = Depends(get_database)
) -> Any:
    product = use_cases.create_product(
        database, factory_id=factory_id, code=body.code, name=body.name
    )
    logger.info("Product created", extra={"fields": {"product_id": str(product.id)}})
    return product


@router.get(
    "/factories/{factory_id}/products",
    response_model=list[ProductResponse],
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def list_products(factory_id: uuid.UUID, database: Database = Depends(get_database)) -> Any:
    return use_cases.list_products(database, factory_id)


@router.get(
    "/products/{product_id}",
    response_model=ProductResponse,
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def get_product(product_id: uuid.UUID, database: Database = Depends(get_database)) -> Any:
    return use_cases.get_product(database, product_id)


# --- Barcode profile versions ----------------------------------------------


@router.post(
    "/products/{product_id}/barcode-profile-versions",
    response_model=BarcodeProfileVersionResponse,
    status_code=201,
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def create_barcode_profile_version(
    product_id: uuid.UUID,
    body: BarcodeProfileVersionCreate,
    database: Database = Depends(get_database),
) -> Any:
    version = use_cases.create_barcode_profile_version(
        database,
        product_id=product_id,
        min_camera_score=body.min_camera_score,
        expected_camera_count=body.expected_camera_count,
        barcode_format=body.barcode_format,
    )
    logger.info(
        "Barcode profile version created",
        extra={
            "fields": {
                "product_id": str(product_id),
                "profile_version_id": str(version.id),
                "version_number": version.version_number,
            }
        },
    )
    return version


@router.get(
    "/products/{product_id}/barcode-profile-versions",
    response_model=list[BarcodeProfileVersionResponse],
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def list_barcode_profile_versions(
    product_id: uuid.UUID, database: Database = Depends(get_database)
) -> Any:
    return use_cases.list_barcode_profile_versions(database, product_id)


@router.get(
    "/products/{product_id}/barcode-profile-versions/{version_number}",
    response_model=BarcodeProfileVersionResponse,
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def get_barcode_profile_version(
    product_id: uuid.UUID, version_number: int, database: Database = Depends(get_database)
) -> Any:
    return use_cases.get_barcode_profile_version(database, product_id, version_number)


@router.get(
    "/products/{product_id}/barcode-profile",
    response_model=BarcodeProfileVersionResponse,
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def get_current_barcode_profile(
    product_id: uuid.UUID, database: Database = Depends(get_database)
) -> Any:
    # The version in force. A Product without one answers 404 with its own error
    # code; no default profile is ever returned.
    return use_cases.get_current_barcode_profile(database, product_id)


# --- errors ----------------------------------------------------------------

# Exception type -> (HTTP status, error code or None for the standard one).
_ERRORS: dict[type[use_cases.ProductConfigurationError], tuple[int, str | None]] = {
    use_cases.FactoryNotFoundError: (404, None),
    use_cases.ProductNotFoundError: (404, None),
    use_cases.BarcodeProfileVersionNotFoundError: (404, None),
    use_cases.BarcodeProfileNotConfiguredError: (404, "barcode_profile_not_configured"),
    use_cases.DuplicateCodeError: (409, None),
}


async def _configuration_error_handler(request: Request, exc: Exception) -> JSONResponse:
    status_code, error_code = _ERRORS[type(exc)]  # type: ignore[index]
    return error_response(status_code, str(exc), error_code=error_code)


async def _invalid_value_handler(request: Request, exc: Exception) -> JSONResponse:
    assert isinstance(exc, InvalidConfigurationValueError)
    # Same body as a request validation error; the rejected value is not echoed.
    return error_response(
        422,
        "Request validation failed.",
        [ErrorDetail(field=f"body.{exc.field}", message=exc.message)],
    )


def register_product_configuration_error_handlers(app: FastAPI) -> None:
    for error_type in _ERRORS:
        app.add_exception_handler(error_type, _configuration_error_handler)
    app.add_exception_handler(InvalidConfigurationValueError, _invalid_value_handler)
