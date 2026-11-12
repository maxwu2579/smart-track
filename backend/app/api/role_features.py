"""Factory permission management, available to SUPER and the factory's ADMIN."""
import uuid
from typing import Annotated

from fastapi import APIRouter, Depends, Request
from pydantic import BaseModel, ConfigDict, Field, StrictInt, StrictStr

from app.api.accounts import require_user
from app.api.dependencies import get_database, require_loopback_connection
from app.application import permissions

router = APIRouter(tags=["permissions"], dependencies=[Depends(require_loopback_connection)])


def manager(request: Request, database=Depends(get_database)):
    if not request.app.state.settings.is_production and not request.headers.get("X-SmartTrack-Session"):
        return None
    return require_user("SUPER", "FACTORY_ADMIN")(request, request.headers.get("X-SmartTrack-Session"), database)


class FeaturesBody(BaseModel):
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)
    expected_version: Annotated[StrictInt, Field(ge=1)]
    features: Annotated[list[StrictStr], Field(max_length=12)]


@router.get("/factories/{factory_id}/role-features")
def read(factory_id: uuid.UUID, actor=Depends(manager), database=Depends(get_database)):
    return permissions.read(database, actor, factory_id)


@router.put("/factories/{factory_id}/role-features/{role}")
def replace(factory_id: uuid.UUID, role: str, body: FeaturesBody, request: Request,
            actor=Depends(manager), database=Depends(get_database)):
    return permissions.replace(database, actor, factory_id, role, body.features, body.expected_version,
                               getattr(request.state, "station", None))
