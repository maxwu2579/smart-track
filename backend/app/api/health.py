from typing import Literal

from fastapi import APIRouter
from pydantic import BaseModel

from app import __version__

router = APIRouter(tags=["health"])


class HealthResponse(BaseModel):
    status: Literal["ok"]
    service: str
    version: str


@router.get("/health", response_model=HealthResponse)
async def get_health() -> HealthResponse:
    # Liveness only. Deliberately reports no configuration, host or environment detail.
    return HealthResponse(status="ok", service="smart-track-backend", version=__version__)
