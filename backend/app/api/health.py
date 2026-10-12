from typing import Literal

from fastapi import APIRouter, Depends
from pydantic import BaseModel

from app import __version__
from app.api.dependencies import get_database
from app.api.errors import ErrorResponse
from app.infrastructure.database import Database

router = APIRouter(tags=["health"])


class HealthResponse(BaseModel):
    status: Literal["ok"]
    service: str
    version: str


class ReadinessResponse(BaseModel):
    status: Literal["ready"]


@router.get("/health", response_model=HealthResponse)
async def get_health() -> HealthResponse:
    # Liveness only. Deliberately reports no configuration, host or environment detail.
    return HealthResponse(status="ok", service="smart-track-backend", version=__version__)


@router.get(
    "/health/ready",
    response_model=ReadinessResponse,
    responses={503: {"model": ErrorResponse}},
)
def get_readiness(database: Database = Depends(get_database)) -> ReadinessResponse:
    # Readiness: the database answers a trivial query. Declared `def`, so the
    # blocking call runs on a worker thread. A failure becomes the standard 503
    # body (see app.api.errors); nothing about the connection is reported.
    database.check_connection()
    return ReadinessResponse(status="ready")
