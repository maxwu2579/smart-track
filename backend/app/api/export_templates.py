"""Export template configuration, scoped by the composition root in Production."""
import uuid
from datetime import datetime

from fastapi import APIRouter, Depends, FastAPI, Query, Request, Response
from pydantic import BaseModel, ConfigDict, StrictInt, StrictStr

from app.api.dependencies import get_database, require_loopback_connection
from app.api.errors import error_response
from app.application import export_templates as use_cases

router = APIRouter(tags=["export templates"], dependencies=[Depends(require_loopback_connection)])


class TemplateBody(BaseModel):
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)
    name: StrictStr
    utc_offset_minutes: StrictInt = 480
    file_format: StrictStr = "xlsx"
    columns: list[dict[str, StrictStr]]


class TemplateChange(TemplateBody):
    expected_version: StrictInt


class TemplateResponse(TemplateBody):
    model_config = ConfigDict(from_attributes=True)
    id: uuid.UUID
    factory_id: uuid.UUID
    name_key: str
    version_number: int
    created_at: datetime
    updated_at: datetime


@router.get("/factories/{factory_id}/export-templates", response_model=list[TemplateResponse])
def list_templates(factory_id: uuid.UUID, database=Depends(get_database)):
    return use_cases.list_templates(database, factory_id)


@router.post("/factories/{factory_id}/export-templates", response_model=TemplateResponse, status_code=201)
def create_template(factory_id: uuid.UUID, body: TemplateBody, database=Depends(get_database)):
    return use_cases.save(database, factory_id=factory_id, **body.model_dump())


@router.get("/export-templates/{template_id}", response_model=TemplateResponse)
def get_template(template_id: uuid.UUID, database=Depends(get_database)):
    return use_cases.get(database, template_id)


@router.put("/export-templates/{template_id}", response_model=TemplateResponse)
def change_template(template_id: uuid.UUID, body: TemplateChange, database=Depends(get_database)):
    return use_cases.save(database, template_id=template_id, **body.model_dump())


@router.delete("/export-templates/{template_id}", status_code=204)
def delete_template(template_id: uuid.UUID, expected_version: int = Query(ge=1), database=Depends(get_database)):
    use_cases.delete(database, template_id, expected_version)
    return Response(status_code=204)


@router.get("/factories/{factory_id}/export-template-sources")
def sources(factory_id: uuid.UUID, database=Depends(get_database)):
    return use_cases.sources(database, factory_id)


def register_export_template_error_handlers(app: FastAPI) -> None:
    async def missing(request: Request, exc: Exception):
        return error_response(404, str(exc), error_code="export_template_not_found")

    async def duplicate(request: Request, exc: Exception):
        return error_response(409, str(exc), error_code="duplicate_template_name")

    app.add_exception_handler(use_cases.ExportTemplateNotFoundError, missing)
    app.add_exception_handler(use_cases.DuplicateTemplateNameError, duplicate)
