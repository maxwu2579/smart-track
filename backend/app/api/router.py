from fastapi import APIRouter

from app.api import health

# "v1" is the API contract version, independent of the product name "V2".
API_V1_PREFIX = "/api/v1"

api_v1_router = APIRouter(prefix=API_V1_PREFIX)
api_v1_router.include_router(health.router)
