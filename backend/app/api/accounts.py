"""Account routes; station credentials and user sessions use separate headers."""
import uuid
from typing import Annotated

from fastapi import APIRouter, Depends, FastAPI, Header, Request, Response
from pydantic import BaseModel, ConfigDict, Field, StrictBool, StrictInt, StrictStr

from app.api.dependencies import get_database, require_loopback_connection
from app.api.errors import error_response
from app.api.middleware import _route_template
from app.application import accounts
from app.application.permissions import effective_features
from app.infrastructure.models import UserAccount

router = APIRouter(tags=["accounts"], dependencies=[Depends(require_loopback_connection)])


class Body(BaseModel):
    model_config = ConfigDict(extra="forbid", hide_input_in_errors=True)


class LoginBody(Body):
    username: Annotated[StrictStr, Field(max_length=1024)]
    password: Annotated[StrictStr, Field(max_length=128)]


class PasswordBody(Body):
    current_password: Annotated[StrictStr, Field(max_length=128)]
    new_password: Annotated[StrictStr, Field(max_length=128)]


class ResetBody(Body):
    password: Annotated[StrictStr, Field(max_length=128)]


class CreateBody(Body):
    username: Annotated[StrictStr, Field(max_length=64)]
    display_name: Annotated[StrictStr, Field(max_length=64)]
    role: StrictStr
    password: Annotated[StrictStr, Field(max_length=128)]


class UpdateBody(Body):
    expected_version: Annotated[StrictInt, Field(ge=1)]
    display_name: StrictStr | None = None
    active: StrictBool | None = None


def _station(request):
    return getattr(request.state, "station", None)


def require_user(*roles):
    def dependency(request: Request, token: str | None = Header(default=None, alias="X-SmartTrack-Session"), database=Depends(get_database)):
        actor, session_id = accounts.current_user(database, token, _station(request))
        if roles and actor.role not in roles:
            raise accounts.AccountError("role_required", 403)
        request.state.user_session_id = session_id
        return actor
    return dependency


# Rules are keyed by the matched route template, never the caller's actual path.
_ROUTE_RULES: dict[tuple[str, str], str] = {
    ("GET", "/api/v1/auth/me"): "signed_in",
    ("POST", "/api/v1/auth/logout"): "signed_in",
    ("POST", "/api/v1/auth/password"): "signed_in",
    ("GET", "/api/v1/factories/{factory_id}/users"): "accounts",
    ("POST", "/api/v1/factories/{factory_id}/users"): "accounts",
    ("PATCH", "/api/v1/users/{user_id}"): "accounts",
    ("POST", "/api/v1/users/{user_id}/password-reset"): "accounts",
    ("GET", "/api/v1/history/scans/export.xlsx"): "history_export",
    ("GET", "/api/v1/history/scans/export.csv"): "history_export",
    ("POST", "/api/v1/factories/{factory_id}/products"): "profiles",
    ("POST", "/api/v1/products/{product_id}/barcode-profile-versions"): "profiles",
    ("POST", "/api/v1/factories/{factory_id}/batches"): "batches",
    ("POST", "/api/v1/factories/{factory_id}/custom-fields"): "fixed_fields",
    ("POST", "/api/v1/custom-fields/{field_id}/versions"): "fixed_fields",
    ("POST", "/api/v1/factories/{factory_id}/export-templates"): "export_templates",
    ("PUT", "/api/v1/export-templates/{template_id}"): "export_templates",
    ("DELETE", "/api/v1/export-templates/{template_id}"): "export_templates",
    ("PUT", "/api/v1/factories/{factory_id}/sap-mappings/{sap_code}"): "sap_mappings",
    ("DELETE", "/api/v1/factories/{factory_id}/sap-mappings/{sap_code}"): "sap_mappings",
    ("PUT", "/api/v1/factories/{factory_id}/operator-recording"): "accounts",
    ("GET", "/api/v1/factories/{factory_id}/audit-events"): "audit",
    ("POST", "/api/v1/license/keys"): "license",
    ("GET", "/api/v1/factories/{factory_id}/production-data/summary"): "super",
    ("POST", "/api/v1/factories/{factory_id}/production-data/clear"): "super",
    ("PUT", "/api/v1/batches/{batch_id}/products/{product_id}"): "signed_in",
    ("POST", "/api/v1/products/{product_id}/carton-batch"): "signed_in",
    ("POST", "/api/v1/factories/{factory_id}/sap-export/requests"): "signed_in",
    ("POST", "/api/v1/factories"): "super",
}


def _check_feature(database, user, feature):
    with database.session() as session:
        allowed = feature in effective_features(session, user)
    if not allowed:
        raise accounts.AccountError("export_not_permitted" if feature == "history_export" else "role_required", 403)


def require_feature(feature):
    def dependency(request: Request, user=Depends(require_user()), database=Depends(get_database)):
        if request.app.state.settings.is_production:
            _check_feature(database, user, feature)
        elif user.role not in ("SUPER", "FACTORY_ADMIN"):
            raise accounts.AccountError("role_required", 403)
        return user
    return dependency


def require_route_role(request: Request, user: UserAccount = Depends(require_user()), database=Depends(get_database)) -> UserAccount:
    """Matched route templates must explicitly grant every production write operation."""
    request.state.user = user
    policy = _ROUTE_RULES.get((request.method, _route_template(request.scope)))
    if policy == "super":
        if user.role != "SUPER":
            raise accounts.AccountError("role_required", 403)
    elif policy == "signed_in":
        pass
    elif policy is not None:
        _check_feature(database, user, policy)
    elif request.method not in ("GET", "HEAD", "OPTIONS"):
        raise accounts.AccountError("role_required", 403)
    return user


def require_account_route(request: Request, database=Depends(get_database)):
    # Login is the only unauthenticated write on this router. Other writes use the same closed route map.
    if (request.method, _route_template(request.scope)) == ("POST", "/api/v1/auth/login"):
        return
    user = require_user()(request, request.headers.get("X-SmartTrack-Session"), database)
    require_route_role(request, user, database)


def view(user, database):
    with database.session() as session:
        features = sorted(effective_features(session, user))
    return {"id": user.id, "username": user.username, "display_name": user.display_name, "role": user.role,
            "factory_id": user.factory_id, "features": features, "active": user.active,
            "version_number": user.version_number}


@router.post("/auth/login")
def login(body: LoginBody, request: Request, response: Response, database=Depends(get_database)):
    response.headers["Cache-Control"] = "no-store"
    token, user = accounts.login(database, body.username, body.password, _station(request))
    result = view(user, database)
    result.pop("active")
    result.pop("version_number")
    return {"session_token": token, "user": result}


@router.post("/auth/logout", status_code=204)
def logout(request: Request, user=Depends(require_user()), database=Depends(get_database)):
    accounts.logout(database, user, request.state.user_session_id, _station(request))
    return Response(status_code=204)


@router.get("/auth/me")
def me(user=Depends(require_user()), database=Depends(get_database)):
    return view(user, database)


@router.post("/auth/password", status_code=204)
def password(body: PasswordBody, request: Request, user=Depends(require_user()), database=Depends(get_database)):
    accounts.change_password(database, user, request.state.user_session_id, body.current_password, body.new_password, _station(request))
    return Response(status_code=204)


@router.get("/factories/{factory_id}/users")
def list_users(factory_id: uuid.UUID, user=Depends(require_feature("accounts")), database=Depends(get_database)):
    return [view(row, database) for row in accounts.list_users(database, user, factory_id)]


@router.post("/factories/{factory_id}/users", status_code=201)
def create_user(factory_id: uuid.UUID, body: CreateBody, request: Request,
                user=Depends(require_feature("accounts")), database=Depends(get_database)):
    return view(accounts.create_user(database, user, factory_id, **body.model_dump(), station=_station(request)), database)


@router.patch("/users/{user_id}")
def update_user(user_id: uuid.UUID, body: UpdateBody, request: Request,
                user=Depends(require_feature("accounts")), database=Depends(get_database)):
    changes = body.model_dump(exclude_unset=True, exclude={"expected_version"})
    if any(value is None for value in changes.values()):
        raise accounts.AccountError("invalid_account", 422)
    return view(accounts.update_user(database, user, user_id, body.expected_version, changes, _station(request)), database)


@router.post("/users/{user_id}/password-reset", status_code=204)
def reset_password(user_id: uuid.UUID, body: ResetBody, request: Request,
                   user=Depends(require_feature("accounts")), database=Depends(get_database)):
    accounts.reset_password(database, user, user_id, body.password, _station(request))
    return Response(status_code=204)


def register_account_error_handlers(app: FastAPI):
    async def handler(request: Request, exc: accounts.AccountError):
        response = error_response(exc.status, str(exc), error_code=exc.code)
        if exc.seconds is not None:
            response.headers["Retry-After"] = str(exc.seconds)
        return response
    app.add_exception_handler(accounts.AccountError, handler)
