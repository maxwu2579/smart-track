"""Factory operator-recording setting."""
import uuid

from fastapi import APIRouter, Depends, Request
from pydantic import BaseModel, ConfigDict, StrictBool

from app.api.dependencies import get_database, require_loopback_connection
from app.application import factory_settings
from app.infrastructure.database import Database

router = APIRouter(tags=["factory settings"], dependencies=[Depends(require_loopback_connection)])


class OperatorRecording(BaseModel):
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)
    enabled: StrictBool


@router.get("/factories/{factory_id}/operator-recording", response_model=OperatorRecording)
def get_operator_recording(factory_id: uuid.UUID, database: Database = Depends(get_database)) -> OperatorRecording:
    return OperatorRecording(enabled=factory_settings.get_operator_recording(database, factory_id))


@router.put("/factories/{factory_id}/operator-recording", response_model=OperatorRecording)
def set_operator_recording(
    factory_id: uuid.UUID, body: OperatorRecording, request: Request, database: Database = Depends(get_database)
) -> OperatorRecording:
    enabled = factory_settings.set_operator_recording(
        database, factory_id, body.enabled,
        actor=getattr(request.state, "user", None), station=getattr(request.state, "station", None),
    )
    return OperatorRecording(enabled=enabled)
