"""Append-only client reports and audit queries."""
import uuid
from datetime import datetime
from typing import Any

from fastapi import APIRouter, Depends, FastAPI, Query, Request, Response
from pydantic import BaseModel, ConfigDict, model_validator

from app.api.dependencies import get_database, require_loopback_connection
from app.api.errors import error_response
from app.application import audit
from app.infrastructure.database import Database

report_router = APIRouter(tags=["audit"], dependencies=[Depends(require_loopback_connection)])
view_router = APIRouter(tags=["audit"], dependencies=[Depends(require_loopback_connection)])


class ReportBody(BaseModel):
    """The bounded client-submitted event, with no additional fields."""
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)
    @model_validator(mode="before")
    @classmethod
    def reject_extra_without_echo(cls, value: Any) -> Any:
        """Do not echo an arbitrary extra field name in validation errors."""
        if isinstance(value, dict) and set(value) - {"action", "factory_id", "details"}:
            raise ValueError("Unexpected field")
        return value

    action: Any
    factory_id: uuid.UUID
    details: dict[str, Any]


@report_router.post("/audit-events", status_code=204)
def report_event(body: ReportBody, request: Request, database: Database = Depends(get_database)) -> Response:
    """Report a local operation of the client."""
    station = getattr(request.state, "station", None)
    authorization = request.headers.get("Authorization", "")
    credential = authorization.partition(" ")[2].strip()
    audit.validate_report(body.action, body.details, (authorization, credential))
    audit.report(database, body.factory_id, body.action, body.details, station)
    return Response(status_code=204)


@view_router.get("/factories/{factory_id}/audit-events")
def list_events(factory_id: uuid.UUID, occurred_from: datetime | None = None, occurred_to: datetime | None = None,
                action: str | None = Query(default=None, max_length=48), limit: int = Query(default=200, ge=1, le=500),
                before: str | None = Query(default=None, max_length=256),
                database: Database = Depends(get_database)) -> dict[str, Any]:
    """List one factory's events."""
    return audit.list_events(database, factory_id, occurred_from=occurred_from, occurred_to=occurred_to,
                             action=action, limit=limit, before=before)


def register_audit_error_handlers(app: FastAPI) -> None:
    async def handler(request: Request, exc: audit.AuditError):  # type: ignore[no-untyped-def]
        return error_response(exc.status, str(exc), error_code=exc.code)

    app.add_exception_handler(audit.AuditError, handler)
