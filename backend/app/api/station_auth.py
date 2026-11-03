"""Station authentication and Factory scope (same-machine production, revision 0009).

Every station route, and in production every configuration and History route,
requires:

1. a loopback connection (both ends), checked first: the backend serves plain
   HTTP on this computer only;
2. `Authorization: Bearer <station credential>` naming an active credential of an
   enabled station (app.application.stations). Missing, malformed, unknown,
   revoked and disabled are one answer, 401, so nothing tells them apart;
3. for configuration and History routes, every Factory, Product, Batch and fixed
   field named in the path or query must belong to the station's Factory.
   Anything else is answered 404, as if it did not exist.

Routes that manage the installation rather than operate a station (creating a
Factory, the History setting) are not station permissions: they answer 403 and
are done with the management command (app.ops.cli), whoever is logged in.

The credential is never logged, echoed or stored by this module.
"""

import logging
import uuid

from fastapi import Depends, FastAPI, Request
from fastapi.responses import JSONResponse

from app.api.dependencies import get_database, require_loopback_connection
from app.api.errors import error_response
from app.application import stations
from app.application.stations import StationContext
from app.infrastructure.database import Database
from app.infrastructure.models import Batch, CustomField, ExportTemplate, Product, UserAccount

logger = logging.getLogger("smarttrack.api.station_auth")

# Longest header value considered at all; a credential is 49 characters.
_MAX_AUTHORIZATION_LENGTH = 256

# (method, path) of routes that need the management permission, which no station
# credential carries. Paths without parameters, compared exactly.
MANAGEMENT_ONLY_ROUTES = frozenset({("POST", "/api/v1/factories")})


class StationAuthenticationError(Exception):
    def __init__(self) -> None:
        super().__init__("A valid station credential is required.")


class ManagementPermissionRequiredError(Exception):
    def __init__(self) -> None:
        super().__init__("This change needs the management permission; use the management command.")


class OutOfStationScopeError(Exception):
    def __init__(self) -> None:
        super().__init__("Not found.")


def require_station(request: Request, database: Database = Depends(get_database)) -> StationContext:
    require_loopback_connection(request)
    header = request.headers.get("authorization", "")
    scheme, _, credential = header.partition(" ")
    station = None
    if 0 < len(header) <= _MAX_AUTHORIZATION_LENGTH and scheme.lower() == "bearer":
        station = stations.authenticate(database, credential.strip())
    if station is None:
        # Never the header or any part of it.
        logger.warning(
            "Station authentication refused",
            extra={"fields": {"error_code": "station_authentication_required", "credential_present": bool(header)}},
        )
        raise StationAuthenticationError()
    request.state.station = station
    request.state.factory_scope = station.factory_id
    return station


def _uuid(value: object) -> uuid.UUID | None:
    try:
        return uuid.UUID(str(value))
    except ValueError:
        return None  # left to the route's own validation (422)


def require_station_scope(
    request: Request,
    station: StationContext = Depends(require_station),
    database: Database = Depends(get_database),
) -> StationContext:
    if (request.method, request.url.path) in MANAGEMENT_ONLY_ROUTES:
        raise ManagementPermissionRequiredError()

    named = {**request.query_params, **request.path_params}
    checks = (
        ("factory_id", None),
        ("product_id", Product),
        ("batch_id", Batch),
        ("field_id", CustomField),
        ("template_id", ExportTemplate),
        ("user_id", UserAccount),
    )
    wanted = [(model, _uuid(named[key])) for key, model in checks if key in named]
    if not wanted:
        return station
    with database.session() as session:
        for model, identifier in wanted:
            if identifier is None:
                continue
            if model is None:
                owner = identifier
            else:
                row = session.get(model, identifier)
                owner = None if row is None else row.factory_id
            if owner != station.factory_id:
                raise OutOfStationScopeError()
    return station


async def _authentication_handler(request: Request, exc: Exception) -> JSONResponse:
    response = error_response(401, str(exc), error_code="station_authentication_required")
    response.headers["WWW-Authenticate"] = "Bearer"
    return response


async def _management_handler(request: Request, exc: Exception) -> JSONResponse:
    return error_response(403, str(exc), error_code="management_permission_required")


async def _scope_handler(request: Request, exc: Exception) -> JSONResponse:
    return error_response(404)


def register_station_auth_error_handlers(app: FastAPI) -> None:
    app.add_exception_handler(StationAuthenticationError, _authentication_handler)
    app.add_exception_handler(ManagementPermissionRequiredError, _management_handler)
    app.add_exception_handler(OutOfStationScopeError, _scope_handler)
