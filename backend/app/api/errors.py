"""Standard error response body and the handlers that produce it."""

import logging
from http import HTTPStatus

from fastapi import FastAPI, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse
from pydantic import BaseModel
from starlette.exceptions import HTTPException as StarletteHTTPException

from app.infrastructure.database import (
    DatabaseCommitOutcomeUnknownError,
    DatabaseNotConfiguredError,
    DatabaseUnavailableError,
)
from app.infrastructure.logging_setup import correlation_id_var

logger = logging.getLogger("smarttrack.api.errors")

_ERROR_CODES = {
    400: "bad_request",
    401: "unauthenticated",
    403: "forbidden",
    404: "not_found",
    405: "method_not_allowed",
    409: "conflict",
    413: "payload_too_large",
    422: "validation_error",
    500: "internal_error",
    503: "service_unavailable",
}


class ErrorDetail(BaseModel):
    field: str
    message: str


class ErrorResponse(BaseModel):
    error_code: str
    message: str
    correlation_id: str | None
    details: list[ErrorDetail] | None = None


def error_response(
    status_code: int,
    message: str | None = None,
    details: list[ErrorDetail] | None = None,
    *,
    error_code: str | None = None,
) -> JSONResponse:
    body = ErrorResponse(
        error_code=error_code or _ERROR_CODES.get(status_code, "http_error"),
        message=message or HTTPStatus(status_code).phrase,
        correlation_id=correlation_id_var.get(),
        details=details,
    )
    return JSONResponse(status_code=status_code, content=body.model_dump(exclude_none=True))


async def _http_exception_handler(request: Request, exc: StarletteHTTPException) -> JSONResponse:
    # The status phrase is used rather than exc.detail so internal text never leaks.
    response = error_response(exc.status_code)
    if exc.headers:
        response.headers.update(exc.headers)
    return response


async def _validation_exception_handler(
    request: Request, exc: RequestValidationError
) -> JSONResponse:
    # Location and message only: the rejected input value is never echoed back.
    details = [
        ErrorDetail(field=".".join(str(part) for part in err["loc"]), message=err["msg"])
        for err in exc.errors()
    ]
    return error_response(422, "Request validation failed.", details)


async def _database_unavailable_handler(request: Request, exc: Exception) -> JSONResponse:
    # One fixed message for "not configured" and "not reachable": the response
    # says nothing about the database host, name, user or why it failed. The log
    # tells the two apart by exception type.
    logger.error(
        "Database is not available",
        exc_info=exc,
        extra={"fields": {"error_code": "service_unavailable"}},
    )
    return error_response(503, "The database is not available.")


async def _commit_outcome_unknown_handler(request: Request, exc: Exception) -> JSONResponse:
    # Not "failed": the change may have been saved. The caller is told to look
    # before sending it again, and gets an error code of its own to act on.
    logger.error(
        "Database commit outcome is unknown",
        exc_info=exc,
        extra={"fields": {"error_code": "commit_outcome_unknown"}},
    )
    return error_response(
        500,
        "It is not known whether the change was saved. Check the current data before retrying.",
        error_code="commit_outcome_unknown",
    )


def register_error_handlers(app: FastAPI) -> None:
    app.add_exception_handler(DatabaseNotConfiguredError, _database_unavailable_handler)
    app.add_exception_handler(DatabaseUnavailableError, _database_unavailable_handler)
    app.add_exception_handler(DatabaseCommitOutcomeUnknownError, _commit_outcome_unknown_handler)
    app.add_exception_handler(StarletteHTTPException, _http_exception_handler)
    app.add_exception_handler(RequestValidationError, _validation_exception_handler)
