"""Operator fixed-field endpoints (Phase 1.1G-M2): create, change, read.

No delete: a field is disabled instead. A change names the version it was made
from (`expected_version`); a stale change is refused (409) and nothing is
written, so a change repeated after an unknown outcome cannot apply twice.

Same restrictions as the other configuration endpoints: not mounted when the
environment is `production` (`app.main`), and every route requires a loopback
connection. Values are never logged.
"""

import logging
import uuid
from datetime import datetime
from typing import Any

from fastapi import APIRouter, Depends, FastAPI, Query, Request, Response
from fastapi.responses import JSONResponse
from pydantic import BaseModel, ConfigDict, StrictBool, StrictInt, StrictStr

from app.api.dependencies import get_database, require_loopback_connection
from app.api.errors import ErrorResponse, error_response
from app.application import custom_fields as use_cases
from app.infrastructure.database import Database

logger = logging.getLogger("smarttrack.api.custom_fields")

router = APIRouter(
    tags=["fixed fields"],
    dependencies=[Depends(require_loopback_connection)],
    responses={403: {"model": ErrorResponse}},
)

_NOT_FOUND = {404: {"model": ErrorResponse}}
_CONFLICT = {409: {"model": ErrorResponse}}
_UNAVAILABLE = {503: {"model": ErrorResponse}}


class _Request(BaseModel):
    # Unknown fields are refused, and a validation error never quotes the input.
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)


class CustomFieldCreate(_Request):
    scope: StrictStr
    # The Factory (scope FACTORY), the Product (PRODUCT) or the Batch (BATCH).
    target_id: uuid.UUID
    name: StrictStr
    value: StrictStr


class CustomFieldChange(_Request):
    expected_version: StrictInt
    name: StrictStr
    value: StrictStr
    enabled: StrictBool


class CustomFieldResponse(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    id: uuid.UUID
    factory_id: uuid.UUID
    scope: str
    target_id: uuid.UUID
    product_id: uuid.UUID | None
    batch_id: uuid.UUID | None
    name: str
    value: str
    enabled: bool
    version_number: int
    created_at: datetime


class CustomFieldVersionResponse(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    custom_field_id: uuid.UUID
    version_number: int
    name: str
    value: str
    enabled: bool
    created_at: datetime


class EffectiveFieldResponse(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    name: str
    value: str
    scope: str
    custom_field_id: uuid.UUID
    version: int


@router.post(
    "/factories/{factory_id}/custom-fields",
    response_model=CustomFieldResponse,
    status_code=201,
    responses={**_NOT_FOUND, **_CONFLICT, **_UNAVAILABLE},
)
def create_custom_field(
    factory_id: uuid.UUID, body: CustomFieldCreate, database: Database = Depends(get_database)
) -> Any:
    field = use_cases.create_custom_field(
        database,
        factory_id=factory_id,
        scope=body.scope,
        target_id=body.target_id,
        name=body.name,
        value=body.value,
    )
    logger.info("Fixed field created", extra={"fields": {"custom_field_id": str(field.id), "scope": field.scope}})
    return field


@router.get(
    "/factories/{factory_id}/custom-fields",
    response_model=list[CustomFieldResponse],
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def list_custom_fields(
    factory_id: uuid.UUID,
    scope: str | None = Query(default=None, max_length=8),
    target_id: uuid.UUID | None = None,
    include_disabled: bool = True,
    database: Database = Depends(get_database),
) -> Any:
    return use_cases.list_custom_fields(
        database, factory_id, scope=scope, target_id=target_id, include_disabled=include_disabled
    )


@router.post(
    "/custom-fields/{field_id}/versions",
    response_model=CustomFieldResponse,
    responses={201: {"model": CustomFieldResponse}, **_NOT_FOUND, **_CONFLICT, **_UNAVAILABLE},
)
def change_custom_field(
    field_id: uuid.UUID, body: CustomFieldChange, response: Response, database: Database = Depends(get_database)
) -> Any:
    # 201 when a version was written; 200 when the change equals the current version.
    field, written = use_cases.update_custom_field(
        database,
        field_id=field_id,
        expected_version=body.expected_version,
        name=body.name,
        value=body.value,
        enabled=body.enabled,
    )
    if written:
        response.status_code = 201
        logger.info(
            "Fixed field changed",
            extra={"fields": {"custom_field_id": str(field.id), "version": field.version_number}},
        )
    return field


@router.get(
    "/custom-fields/{field_id}/versions",
    response_model=list[CustomFieldVersionResponse],
    responses={**_NOT_FOUND, **_UNAVAILABLE},
)
def list_custom_field_versions(field_id: uuid.UUID, database: Database = Depends(get_database)) -> Any:
    return use_cases.list_versions(database, field_id)


@router.get(
    "/products/{product_id}/effective-fields",
    response_model=list[EffectiveFieldResponse],
    responses={**_NOT_FOUND, **_CONFLICT, **_UNAVAILABLE},
)
def list_effective_fields(
    product_id: uuid.UUID, batch_id: uuid.UUID | None = None, database: Database = Depends(get_database)
) -> Any:
    # The same resolution a scan uses (Batch > Product > Factory). Read only.
    return use_cases.effective_fields(database, product_id=product_id, batch_id=batch_id)


# --- errors ----------------------------------------------------------------------

_ERRORS: dict[type[use_cases.CustomFieldError], tuple[int, str | None]] = {
    use_cases.CustomFieldNotFoundError: (404, None),
    use_cases.TargetFactoryMismatchError: (409, "target_factory_mismatch"),
    use_cases.DuplicateFieldNameError: (409, "duplicate_field_name"),
    use_cases.StaleVersionError: (409, "stale_version"),
}


async def _error_handler(request: Request, exc: Exception) -> JSONResponse:
    status_code, error_code = _ERRORS[type(exc)]  # type: ignore[index]
    return error_response(status_code, str(exc), error_code=error_code)


def register_custom_field_error_handlers(app: FastAPI) -> None:
    for error_type in _ERRORS:
        app.add_exception_handler(error_type, _error_handler)
