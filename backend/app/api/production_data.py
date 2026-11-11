"""SUPER-only routes to clear a Factory's production data (app.application.production_data)."""
import uuid
from typing import Annotated, Any

from fastapi import APIRouter, Depends, FastAPI, Request
from pydantic import BaseModel, ConfigDict, Field, StrictBool, StrictStr

from app.api.accounts import require_user
from app.api.dependencies import get_database, require_loopback_connection
from app.api.errors import error_response
from app.application import production_data
from app.infrastructure.database import Database
from app.infrastructure.models import UserAccount

router = APIRouter(tags=["production data"], dependencies=[Depends(require_loopback_connection)])


class ClearBody(BaseModel):
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)
    confirm_factory_code: Annotated[StrictStr, Field(max_length=256)]
    include_batches: StrictBool = False
    include_sap_mappings: StrictBool = False


def get_backup_function(request: Request) -> production_data.BackupFunction | None:
    """The backup taken before a clear: set by create_app under `serve`; replaced in tests."""
    return getattr(request.app.state, "production_backup", None)


@router.get("/factories/{factory_id}/production-data/summary")
def summary(factory_id: uuid.UUID, user: UserAccount = Depends(require_user("SUPER")),
            database: Database = Depends(get_database)) -> dict[str, int]:
    """What a clear would delete now."""
    return production_data.counts(database, factory_id)


@router.post("/factories/{factory_id}/production-data/clear")
def clear(factory_id: uuid.UUID, body: ClearBody, request: Request,
          user: UserAccount = Depends(require_user("SUPER")), database: Database = Depends(get_database),
          backup: production_data.BackupFunction | None = Depends(get_backup_function)) -> dict[str, Any]:
    """Back up, then delete the Factory's scans (and optionally Batches and SAP mappings). Waits for the backup."""
    return production_data.clear(database, factory_id, body.confirm_factory_code,
                                 include_batches=body.include_batches,
                                 include_sap_mappings=body.include_sap_mappings, backup=backup,
                                 actor=user, station=getattr(request.state, "station", None))


def register_production_data_error_handlers(app: FastAPI) -> None:
    async def handler(request: Request, exc: production_data.ProductionDataError):  # type: ignore[no-untyped-def]
        return error_response(exc.status, str(exc), error_code=exc.code)

    app.add_exception_handler(production_data.ProductionDataError, handler)
