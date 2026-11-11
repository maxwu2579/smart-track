"""SAP -> DN mapping routes: read by every signed-in user, changed by hand by administrators.

The import folders are never exposed or set here: only the `sap-import` management command sets them.
In production the router is mounted behind the station scope and the route role policy, so a change
(PUT, DELETE) needs SUPER or FACTORY_ADMIN.
"""
import uuid
from typing import Annotated, Any

from fastapi import APIRouter, Depends, FastAPI, Query, Request, Response
from pydantic import BaseModel, ConfigDict, Field, StrictStr

from app.api.dependencies import get_database, require_loopback_connection
from app.api.errors import error_response
from app.application import sap_export, sap_import
from app.infrastructure.database import Database

router = APIRouter(tags=["sap mappings"], dependencies=[Depends(require_loopback_connection)])


class MappingBody(BaseModel):
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)
    dn_number: Annotated[StrictStr, Field(max_length=256)]
    customer: Annotated[StrictStr, Field(max_length=1024)]


@router.get("/factories/{factory_id}/sap-mappings")
def list_mappings(factory_id: uuid.UUID, q: str | None = Query(default=None, max_length=200),
                  limit: int = Query(default=200, ge=1, le=500), offset: int = Query(default=0, ge=0),
                  database: Database = Depends(get_database)) -> dict[str, Any]:
    """One page of the Factory's mappings, ordered by SAP code."""
    return sap_import.list_mappings(database, factory_id, q, limit, offset)


@router.get("/factories/{factory_id}/sap-mappings/{sap_code}")
def get_mapping(factory_id: uuid.UUID, sap_code: str, database: Database = Depends(get_database)) -> dict[str, Any]:
    """The mapping of one SAP code; 404 when there is none."""
    sap_import.list_mappings(database, factory_id, None, 1, 0)  # 404 for an unknown Factory
    found = sap_import.lookup(database, factory_id, sap_code)
    if found is None:
        raise sap_import.SapImportError("mapping_not_found", "The SAP code has no mapping.", 404)
    return found


@router.put("/factories/{factory_id}/sap-mappings/{sap_code}")
def save_mapping(factory_id: uuid.UUID, sap_code: str, body: MappingBody, request: Request,
                 database: Database = Depends(get_database)) -> dict[str, Any]:
    """Create or change one mapping by hand (source MANUAL)."""
    return sap_import.save_manual(database, factory_id, sap_code, body.dn_number, body.customer,
                                  actor=getattr(request.state, "user", None),
                                  station=getattr(request.state, "station", None))


@router.delete("/factories/{factory_id}/sap-mappings/{sap_code}", status_code=204)
def delete_mapping(factory_id: uuid.UUID, sap_code: str, request: Request,
                   database: Database = Depends(get_database)) -> Response:
    """Remove one mapping by hand."""
    sap_import.delete_manual(database, factory_id, sap_code, actor=getattr(request.state, "user", None),
                             station=getattr(request.state, "station", None))
    return Response(status_code=204)


@router.get("/factories/{factory_id}/sap-import-status")
def import_status(factory_id: uuid.UUID, database: Database = Depends(get_database)) -> dict[str, Any]:
    """The importer's state, without folder paths."""
    return sap_import.status(database, factory_id)


class ExportRequestBody(BaseModel):
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)
    batch_id: uuid.UUID


@router.post("/factories/{factory_id}/sap-export/requests", status_code=202)
def request_export(factory_id: uuid.UUID, body: ExportRequestBody,
                   database: Database = Depends(get_database)) -> dict[str, bool]:
    """Queue the Batch the client has just unlocked (any signed-in user). `queued` is false when the export
    is off or runs by interval. The export itself runs in the background and never blocks production."""
    return {"queued": sap_export.request_batch(database, factory_id, body.batch_id)}


@router.get("/factories/{factory_id}/sap-export-status")
def export_status(factory_id: uuid.UUID, database: Database = Depends(get_database)) -> dict[str, Any]:
    """The automatic export's state, without folder paths."""
    return sap_export.status(database, factory_id)


def register_sap_mapping_error_handlers(app: FastAPI) -> None:
    async def handler(request: Request, exc: sap_import.SapImportError | sap_export.SapExportError):  # type: ignore[no-untyped-def]
        return error_response(exc.status, str(exc), error_code=exc.code)

    app.add_exception_handler(sap_import.SapImportError, handler)
    app.add_exception_handler(sap_export.SapExportError, handler)
