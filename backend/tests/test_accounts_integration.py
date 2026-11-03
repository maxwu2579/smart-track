"""Account integration tests use only the guarded disposable PostgreSQL target."""
import json
import logging
import uuid
from types import SimpleNamespace

import pytest
from sqlalchemy import select, text
from sqlalchemy.exc import IntegrityError

from app.application import accounts, product_configuration
from app.infrastructure.models import AuditEvent, UserAccount, UserSession
from tests.conftest import loopback_client
from tests.database_support import TEST_DATABASE_URL

pytestmark = pytest.mark.skipif(not TEST_DATABASE_URL, reason="STV2_TEST_DATABASE_URL is not set")
PASSWORD = "Synthetic-password-9321"


@pytest.fixture
def setup(clean_database):
    factory = product_configuration.create_factory(clean_database, code="A", name="A")
    other = product_configuration.create_factory(clean_database, code="B", name="B")
    accounts.management_super_set(clean_database, "superuser", PASSWORD)
    _, supervisor = accounts.login(clean_database, "superuser", PASSWORD)
    operator = accounts.create_user(clean_database, supervisor, factory.id, "operator", "Operator", "OPERATOR", PASSWORD)
    return clean_database, factory, other, supervisor, operator


def test_super_is_unique(setup):
    database, *_ = setup
    with pytest.raises(IntegrityError):
        with database.transaction() as session:
            session.add(UserAccount(id=uuid.uuid4(), username="super2", username_key="super2", display_name="S",
                role="SUPER", password_hash="placeholder"))
            session.flush()


def test_invalid_login_is_uniform(setup):
    database, *_ = setup
    for username, password in (("missing", PASSWORD), ("operator", "incorrect-password")):
        with pytest.raises(accounts.AccountError) as exc:
            accounts.login(database, username, password)
        assert exc.value.code == "invalid_login"
    token, user = accounts.login(database, "operator", PASSWORD)
    assert token and user.username == "operator"


def test_five_failures_lock_account(setup):
    database, *_ = setup
    for _ in range(5):
        with pytest.raises(accounts.AccountError) as exc:
            accounts.login(database, "operator", "wrong-password")
        assert exc.value.code == "invalid_login"
    with pytest.raises(accounts.AccountError) as exc:
        accounts.login(database, "operator", PASSWORD)
    assert exc.value.code == "account_locked" and exc.value.seconds > 0


def test_session_is_bound_to_station(setup):
    database, factory, *_ = setup
    station1 = SimpleNamespace(station_id=uuid.uuid4(), factory_id=factory.id)
    station2 = SimpleNamespace(station_id=uuid.uuid4(), factory_id=factory.id)
    from app.infrastructure.models import Station
    with database.transaction() as session:
        session.add_all([Station(id=station1.station_id, factory_id=factory.id, code="S1", name="Station 1"),
                         Station(id=station2.station_id, factory_id=factory.id, code="S2", name="Station 2")])
    token, _ = accounts.login(database, "operator", PASSWORD, station1)
    with pytest.raises(accounts.AccountError) as exc:
        accounts.current_user(database, token, station2)
    assert exc.value.code == "session_required"


def test_password_change_ends_other_sessions(setup):
    database, *_ = setup
    first, user = accounts.login(database, "operator", PASSWORD)
    second, _ = accounts.login(database, "operator", PASSWORD)
    _, session_id = accounts.current_user(database, first)
    accounts.change_password(database, user, session_id, PASSWORD, "new-synthetic-password")
    assert accounts.current_user(database, first)
    with pytest.raises(accounts.AccountError):
        accounts.current_user(database, second)


def test_disabling_account_ends_sessions(setup):
    database, _, _, supervisor, operator = setup
    token, _ = accounts.login(database, "operator", PASSWORD)
    accounts.update_user(database, supervisor, operator.id, operator.version_number, {"active": False})
    with pytest.raises(accounts.AccountError):
        accounts.current_user(database, token)


def test_admin_cannot_list_other_factory(setup, make_app):
    from app.application import stations

    database, factory, other, supervisor, _ = setup
    admin = accounts.create_user(database, supervisor, factory.id, "admin", "Admin", "FACTORY_ADMIN", PASSWORD)
    foreign = accounts.create_user(database, supervisor, other.id, "foreign", "Foreign", "OPERATOR", PASSWORD)
    with pytest.raises(accounts.AccountError) as exc:
        accounts.list_users(database, admin, other.id)
    assert exc.value.status == 404
    _, credential = stations.add_station(database, factory_code="A", code="ST1", name="Station")
    app = make_app(environment="production", installation_id="synthetic-accounts-test", database_url=TEST_DATABASE_URL)
    with loopback_client(app) as client:
        headers = {"Authorization": f"Bearer {credential}"}
        result = client.post("/api/v1/auth/login", headers=headers, json={"username": "admin", "password": PASSWORD})
        assert result.status_code == 200
        headers["X-SmartTrack-Session"] = result.json()["session_token"]
        assert client.get(f"/api/v1/factories/{other.id}/users", headers=headers).status_code == 404
        assert client.patch(f"/api/v1/users/{foreign.id}", headers=headers,
                            json={"expected_version": 1, "active": False}).status_code == 404


def test_no_password_or_token_in_responses_audit_or_logs(setup, make_app, caplog):
    database, *_ = setup
    app = make_app(database_url=TEST_DATABASE_URL)
    caplog.set_level(logging.INFO)
    with loopback_client(app) as client:
        result = client.post("/api/v1/auth/login", json={"username": "operator", "password": PASSWORD})
        assert result.status_code == 200
        token = result.json()["session_token"]
        assert PASSWORD not in result.text and token not in json.dumps(result.json()["user"])
        assert result.headers["cache-control"] == "no-store"
        me = client.get("/api/v1/auth/me", headers={"X-SmartTrack-Session": token})
        assert me.status_code == 200 and PASSWORD not in me.text and token not in me.text
        invalid = client.post("/api/v1/auth/login", json={"username": "operator", "password": [PASSWORD]})
        assert PASSWORD not in invalid.text
    with database.session() as session:
        audit = session.scalars(select(AuditEvent)).all()
        text_dump = str([(e.actor_username, e.action, e.details) for e in audit])
        hashes = session.scalars(select(UserSession.token_sha256)).all()
    assert PASSWORD not in text_dump and token not in text_dump and token not in hashes
    assert all(PASSWORD not in str(record.__dict__) and token not in str(record.__dict__) for record in caplog.records)


def _production_client(setup, make_app):
    """Create a station-scoped production app over the guarded test database."""
    from app.application import stations

    database, factory, *_ = setup
    _, credential = stations.add_station(database, factory_code=factory.code, code="ST1", name="Station")
    app = make_app(environment="production", installation_id="synthetic-route-roles", database_url=TEST_DATABASE_URL)
    return loopback_client(app), {"Authorization": f"Bearer {credential}"}


def _login_headers(client, station_headers, username):
    result = client.post("/api/v1/auth/login", headers=station_headers,
                         json={"username": username, "password": PASSWORD})
    assert result.status_code == 200
    return {**station_headers, "X-SmartTrack-Session": result.json()["session_token"]}


def test_production_business_read_requires_session(setup, make_app):
    _, factory, *_ = setup
    client, headers = _production_client(setup, make_app)
    with client:
        result = client.get(f"/api/v1/factories/{factory.id}/products", headers=headers)
    assert result.status_code == 401
    assert result.json()["error_code"] == "session_required"


def test_operator_can_read_and_associate_but_cannot_create_product(setup, make_app):
    from app.application import batches

    database, factory, *_ = setup
    product = product_configuration.create_product(database, factory_id=factory.id, code="P", name="Product")
    batch = batches.create_batch(database, factory_id=factory.id, code="B")
    client, station_headers = _production_client(setup, make_app)
    with client:
        headers = _login_headers(client, station_headers, "operator")
        assert client.get(f"/api/v1/factories/{factory.id}/products", headers=headers).status_code == 200
        assert client.put(f"/api/v1/batches/{batch.id}/products/{product.id}", headers=headers).status_code == 201
        denied = client.post(f"/api/v1/factories/{factory.id}/products", headers=headers,
                             json={"code": "NEW", "name": "New"})
        assert denied.status_code == 403 and denied.json()["error_code"] == "role_required"


def test_operator_export_requires_explicit_permission(setup, make_app):
    from app.application import export_templates

    database, factory, _, supervisor, operator = setup
    template = export_templates.save(database, factory_id=factory.id, name="CSV", utc_offset_minutes=0,
        file_format="csv", columns=[{"source": "barcode", "header": "Barcode"}])
    client, station_headers = _production_client(setup, make_app)
    with client:
        headers = _login_headers(client, station_headers, "operator")
        params = {"template_id": str(template.id)}
        denied = client.get("/api/v1/history/scans/export.csv", headers=headers, params=params)
        assert denied.status_code == 403 and denied.json()["error_code"] == "export_not_permitted"
        accounts.update_user(database, supervisor, operator.id, operator.version_number, {"can_export_history": True})
        assert client.get("/api/v1/history/scans/export.csv", headers=headers, params=params).status_code == 200


def test_factory_creation_stays_a_management_command(setup, make_app):
    database, factory, _, supervisor, _ = setup
    accounts.create_user(database, supervisor, factory.id, "admin", "Admin", "FACTORY_ADMIN", PASSWORD)
    client, station_headers = _production_client(setup, make_app)
    with client:
        admin = _login_headers(client, station_headers, "admin")
        supplier = _login_headers(client, station_headers, "superuser")
        for headers in (admin, supplier):
            denied = client.post("/api/v1/factories", headers=headers, json={"code": "C", "name": "Factory C"})
            assert denied.status_code == 403 and denied.json()["error_code"] == "management_permission_required"


def test_station_history_setting_remains_available_without_session(setup, make_app):
    client, station_headers = _production_client(setup, make_app)
    with client:
        assert client.get("/api/v1/history-setting", headers=station_headers).status_code == 200
