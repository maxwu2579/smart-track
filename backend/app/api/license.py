"""License status and administrator key application routes."""
from datetime import UTC, datetime
from typing import Annotated

from fastapi import APIRouter, Depends, FastAPI, Request
from pydantic import BaseModel, ConfigDict, Field, StrictStr, model_validator

from app.api.dependencies import get_database, require_loopback_connection
from app.api.errors import error_response
from app.application import license
from app.infrastructure.database import Database
from app.infrastructure.machine_id import get_machine_id

router = APIRouter(tags=["license"], dependencies=[Depends(require_loopback_connection)])


class KeyBody(BaseModel):
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)
    key: Annotated[StrictStr, Field(max_length=400)]

    @model_validator(mode="before")
    @classmethod
    def refuse_extra_without_echo(cls, value: object) -> object:
        if isinstance(value, dict) and set(value) - {"key"}:
            raise ValueError("Unexpected field")
        return value


@router.get("/license")
def get_status(request: Request, database: Database = Depends(get_database)) -> dict:
    """Read the local license status for the signed-in operator."""
    return license.status(database, datetime.now(UTC), get_machine_id(), enforced=request.app.state.settings.is_production)


@router.post("/license/keys")
def apply(body: KeyBody, request: Request, database: Database = Depends(get_database)) -> dict:
    """Apply a signed code, without exposing it in results or logs."""
    return license.apply_key(database, body.key, getattr(request.state, "user", None),
        getattr(request.state, "station", None), datetime.now(UTC), get_machine_id(),
        enforced=request.app.state.settings.is_production)


def register_license_error_handlers(app: FastAPI) -> None:
    async def handler(request: Request, exc: Exception):
        assert isinstance(exc, license.LicenseError)
        return error_response(exc.status, str(exc), error_code=exc.code)
    app.add_exception_handler(license.LicenseError, handler)
