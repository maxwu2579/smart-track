"""Factory feature permissions through real production-mode routes and guarded PostgreSQL."""
import uuid
from concurrent.futures import ThreadPoolExecutor

import pytest
from fastapi import Depends
from sqlalchemy import select, text

from app.api.accounts import require_account_route, require_route_role
from app.api.station_auth import require_station_scope
from app.application import accounts, permissions, product_configuration, stations
from app.domain.permissions import FEATURES, OPERATOR_FEATURES
from app.infrastructure.models import AuditEvent, FactoryRoleFeature
from tests.conftest import loopback_client
from tests.database_support import TEST_DATABASE_URL
from tests.test_accounts_integration import PASSWORD, _login_headers

pytestmark = pytest.mark.skipif(not TEST_DATABASE_URL, reason="STV2_TEST_DATABASE_URL is not set")


@pytest.fixture
def context(clean_database, make_app):
    db = clean_database
    factory = product_configuration.create_factory(db, code="P", name="Permissions")
    other = product_configuration.create_factory(db, code="O", name="Other")
    accounts.management_super_set(db, "superuser", PASSWORD)
    _, supervisor = accounts.login(db, "superuser", PASSWORD)
    accounts.create_user(db, supervisor, factory.id, "admin", "Admin", "FACTORY_ADMIN", PASSWORD)
    accounts.create_user(db, supervisor, factory.id, "operator", "Operator", "OPERATOR", PASSWORD)
    _, credential = stations.add_station(db, factory_code="P", code="S", name="Fake station")
    app = make_app(environment="production", installation_id="synthetic-permissions", database_url=TEST_DATABASE_URL)
    with loopback_client(app) as client:
        station = {"Authorization": f"Bearer {credential}"}
        headers = {role: _login_headers(client, station, username) for role, username in
                   (("super", "superuser"), ("admin", "admin"), ("op", "operator"))}
        yield db, factory, other, supervisor, client, station, headers, app


def _set(context, actor, role, features, factory=None, version=None):
    db, home, other, supervisor, client, station, headers, app = context
    target = factory or home
    if version is None:
        version = permissions.read(db, supervisor, target.id)["version"]
    return client.put(f"/api/v1/factories/{target.id}/role-features/{role}", headers=headers[actor],
                      json={"expected_version": version, "features": features})


def test_features_apply_at_next_request_and_new_factories_start_closed(context):
    db, factory, other, supervisor, client, station, headers, _ = context
    path = f"/api/v1/factories/{factory.id}/products"
    body = {"code": "P1", "name": "First"}
    assert client.post(path, headers=headers["admin"], json=body).status_code == 403
    assert client.get("/api/v1/auth/me", headers=headers["admin"]).json()["features"] == []
    assert _set(context, "super", "FACTORY_ADMIN", ["profiles"]).status_code == 200
    assert client.post(path, headers=headers["admin"], json=body).status_code == 201
    assert client.get("/api/v1/auth/me", headers=headers["admin"]).json()["features"] == ["profiles"]
    assert _set(context, "admin", "OPERATOR", ["profiles"]).status_code == 200
    assert client.post(path, headers=headers["op"], json={"code": "P2", "name": "Second"}).status_code == 201
    assert _set(context, "super", "FACTORY_ADMIN", []).status_code == 200
    assert client.post(path, headers=headers["admin"], json={"code": "P3", "name": "Third"}).status_code == 403
    assert client.post(path, headers=headers["op"], json={"code": "P4", "name": "Fourth"}).status_code == 403
    assert client.get(path, headers=headers["op"]).status_code == 200
    assert client.get(f"/api/v1/factories/{factory.id}/batches", headers=headers["op"]).status_code == 200
    assert client.get("/api/v1/auth/me", headers=headers["super"]).json()["features"] == sorted(FEATURES)
    assert "can_export_history" not in client.get("/api/v1/auth/me", headers=headers["op"]).json()


def test_role_and_factory_scope_and_dangerous_features(context):
    db, factory, other, supervisor, client, station, headers, _ = context
    assert _set(context, "admin", "FACTORY_ADMIN", ["profiles"]).status_code == 403
    assert _set(context, "admin", "OPERATOR", [], factory=other).status_code == 403
    assert client.get(f"/api/v1/factories/{other.id}/role-features", headers=headers["admin"]).status_code == 403
    assert client.get(f"/api/v1/factories/{factory.id}/role-features", headers=headers["op"]).status_code == 403
    assert _set(context, "op", "OPERATOR", []).status_code == 403
    assert _set(context, "admin", "OPERATOR", ["profiles"]).status_code == 422
    assert _set(context, "super", "FACTORY_ADMIN", list(FEATURES)).status_code == 200
    for feature in set(FEATURES) - OPERATOR_FEATURES:
        assert _set(context, "super", "OPERATOR", [feature]).status_code == 422
        assert _set(context, "admin", "OPERATOR", [feature]).status_code == 422
    assert _set(context, "super", "OPERATOR", ["unknown"]).status_code == 422
    assert _set(context, "super", "OPERATOR", ["profiles", "profiles"]).status_code == 422
    assert client.get(f"/api/v1/factories/{factory.id}/users", headers=headers["op"]).status_code == 403
    assert client.get(f"/api/v1/factories/{factory.id}/audit-events", headers=headers["op"]).status_code == 403
    assert client.post(f"/api/v1/factories/{factory.id}/users", headers=headers["admin"], json={
        "username": "another", "display_name": "Admin", "role": "FACTORY_ADMIN", "password": PASSWORD}).status_code == 403


def test_cascading_revocation_is_persisted_and_audited_once(context):
    db, factory, other, supervisor, client, station, headers, _ = context
    assert _set(context, "super", "FACTORY_ADMIN", ["sap_mappings", "profiles"]).status_code == 200
    assert _set(context, "admin", "OPERATOR", ["sap_mappings", "profiles"]).status_code == 200
    with db.session() as session:
        before = len(session.scalars(select(AuditEvent).where(AuditEvent.action == "role_features_changed")).all())
    response = _set(context, "super", "FACTORY_ADMIN", ["profiles"])
    assert response.status_code == 200 and response.json()["operator"] == ["profiles"]
    with db.session() as session:
        events = session.scalars(select(AuditEvent).where(AuditEvent.action == "role_features_changed")
                                 .order_by(AuditEvent.occurred_at)).all()
        assert len(events) == before + 1
        assert events[-1].actor_username == "superuser" and events[-1].factory_id == factory.id
        assert events[-1].details == {"role": "FACTORY_ADMIN", "enabled": [], "disabled": ["sap_mappings"],
                                      "operator_disabled": ["sap_mappings"]}
        assert session.scalar(select(FactoryRoleFeature).where(FactoryRoleFeature.role == "OPERATOR",
                              FactoryRoleFeature.feature == "sap_mappings")) is None
    assert _set(context, "super", "FACTORY_ADMIN", ["profiles", "sap_mappings"]).status_code == 200
    assert "sap_mappings" not in client.get("/api/v1/auth/me", headers=headers["op"]).json()["features"]


def test_version_conflicts_do_not_overwrite_permissions(context):
    db, factory, other, supervisor, client, station, headers, _ = context
    assert _set(context, "super", "FACTORY_ADMIN", ["profiles"], version=1).status_code == 200
    assert _set(context, "super", "FACTORY_ADMIN", ["batches"], version=1).status_code == 409
    def save(feature):
        try:
            permissions.replace(db, supervisor, factory.id, "FACTORY_ADMIN", [feature], 2)
            return 200
        except accounts.AccountError as exc:
            return exc.status
    with ThreadPoolExecutor(max_workers=2) as pool:
        assert sorted(pool.map(save, ["profiles", "batches"])) == [200, 409]


def test_unclassified_write_is_denied_even_to_super_and_station_reads_still_work(context):
    db, factory, other, supervisor, client, station, headers, app = context
    app.add_api_route("/api/v1/unclassified", lambda: {"ok": True}, methods=["POST"],
                      dependencies=[Depends(require_station_scope), Depends(require_route_role)])
    assert client.post("/api/v1/unclassified", headers=headers["super"]).status_code == 403
    app.add_api_route("/api/v1/auth/unclassified", lambda: {"ok": True}, methods=["POST"],
                      dependencies=[Depends(require_station_scope), Depends(require_account_route)])
    assert client.post("/api/v1/auth/unclassified", headers=headers["super"]).status_code == 403
    assert client.get("/api/v1/history-setting", headers=station).status_code == 200
    assert client.get("/api/v1/license", headers=headers["op"]).status_code == 200


def test_development_role_feature_routes_do_not_require_login(clean_database, make_app):
    factory = product_configuration.create_factory(clean_database, code="D", name="Development")
    with loopback_client(make_app(database_url=TEST_DATABASE_URL)) as client:
        path = f"/api/v1/factories/{factory.id}/role-features"
        assert client.get(path).status_code == 200
        assert client.put(path + "/FACTORY_ADMIN", json={"expected_version": 1, "features": ["profiles"]}).status_code == 200
