"""Account integration tests use only the guarded disposable PostgreSQL target."""
import json
import logging
import uuid
from types import SimpleNamespace

import pytest
from sqlalchemy import select, text
from sqlalchemy.exc import IntegrityError

from app.application import accounts, product_configuration, permissions
from app.domain.permissions import FEATURES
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
    permissions.replace(clean_database, supervisor, factory.id, "FACTORY_ADMIN", list(FEATURES), 1)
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
        permissions.replace(database, supervisor, factory.id, "OPERATOR", ["history_export"], 2)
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


def _recording_scan_setup(setup, make_app):
    """Prepare one configured product, station, and two station-bound users."""
    from decimal import Decimal
    from app.application import batches

    database, factory, _, supervisor, operator = setup
    product = product_configuration.create_product(database, factory_id=factory.id, code="P", name="Product")
    product_configuration.create_barcode_profile_version(
        database, product_id=product.id, min_camera_score=Decimal("50"), expected_camera_count=12, barcode_format={},
    )
    batch = batches.create_batch(database, factory_id=factory.id, code="B")
    admin = accounts.create_user(database, supervisor, factory.id, "admin", "Admin", "FACTORY_ADMIN", PASSWORD)
    client, station = _production_client(setup, make_app)
    body = {
        "source_event_id": str(uuid.uuid4()), "product_id": str(product.id), "batch_id": str(batch.id),
        "barcode": "SYNTHETIC-OPERATOR-1", "camera_score": "90", "camera_count": 12,
        "captured_at": "2026-01-02T03:04:05Z", "scan_source": "CAMERA",
    }
    return database, factory, operator, admin, client, station, body


def _history_operator(database, event_id):
    from app.infrastructure.models import ScanHistory

    with database.session() as session:
        row = session.get(ScanHistory, uuid.UUID(str(event_id)))
        return None if row is None else (row.operator_user_id, row.operator_username)


def test_operator_recording_switch_roles_and_atomic_audit(setup, make_app):
    database, factory, operator, admin, client, station, _ = _recording_scan_setup(setup, make_app)
    path = f"/api/v1/factories/{factory.id}/operator-recording"
    with client:
        user_headers = _login_headers(client, station, "operator")
        admin_headers = _login_headers(client, station, "admin")
        assert client.get(path, headers=user_headers).json() == {"enabled": False}
        denied = client.put(path, headers=user_headers, json={"enabled": True})
        assert denied.status_code == 403 and denied.json()["error_code"] == "role_required"
        assert client.put(path, headers=admin_headers, json={"enabled": True}).json() == {"enabled": True}
        assert client.put(path, headers=admin_headers, json={"enabled": True}).status_code == 200
        assert client.put(path, headers=admin_headers, json={"enabled": False, "extra": 1}).status_code == 422
    with database.session() as session:
        changes = session.scalars(select(AuditEvent).where(AuditEvent.action == "setting_changed")).all()
        assert len(changes) == 1
        assert changes[0].actor_user_id == admin.id and changes[0].factory_id == factory.id
        assert changes[0].station_id is not None
        assert changes[0].details == {"setting": "record_operator", "enabled": True}


def test_enabled_records_operator_in_station_and_fake_mode(setup, make_app):
    from app.application import factory_settings

    database, factory, operator, _, client, station, body = _recording_scan_setup(setup, make_app)
    factory_settings.set_operator_recording(database, factory.id, True)
    with client:
        headers = _login_headers(client, station, "operator")
        result = client.post("/api/v1/scan-events", json=body, headers=headers)
        assert result.status_code == 201
    assert _history_operator(database, body["source_event_id"]) == (operator.id, operator.username)
    fake = loopback_client(make_app(database_url=TEST_DATABASE_URL, internal_fake_scan_enabled=True))
    with fake:
        login = fake.post("/api/v1/auth/login", json={"username": "operator", "password": PASSWORD})
        assert login.status_code == 200
        fake_body = {**body, "source_event_id": str(uuid.uuid4()), "barcode": "SYNTHETIC-FAKE-1"}
        fake_body.pop("scan_source")
        result = fake.post("/api/v1/internal/fake/scan-events", json=fake_body,
                           headers={"X-SmartTrack-Session": login.json()["session_token"]})
        assert result.status_code == 201
    assert _history_operator(database, fake_body["source_event_id"]) == (operator.id, operator.username)


def test_missing_invalid_wrong_station_and_unavailable_session_do_not_reject_scans(setup, make_app, monkeypatch):
    from app.application import factory_settings, stations
    from sqlalchemy.exc import OperationalError

    database, factory, _, _, client, station, body = _recording_scan_setup(setup, make_app)
    factory_settings.set_operator_recording(database, factory.id, True)
    _, second_credential = stations.add_station(database, factory_code=factory.code, code="ST2", name="Station 2")
    with client:
        wrong_station = _login_headers(client, {"Authorization": f"Bearer {second_credential}"}, "operator")
        for index, extra in enumerate(({}, {"X-SmartTrack-Session": "invalid"},
                                       {"X-SmartTrack-Session": wrong_station["X-SmartTrack-Session"]})):
            current = {**body, "source_event_id": str(uuid.uuid4()), "barcode": f"NO-OPERATOR-{index}"}
            result = client.post("/api/v1/scan-events", json=current, headers={**station, **extra})
            assert result.status_code == 201
            assert _history_operator(database, current["source_event_id"]) == (None, None)
        # A busy session row must not stall the scan behind another request.
        from app.infrastructure.models import UserSession
        headers = _login_headers(client, station, "operator")
        digest = accounts._digest(headers["X-SmartTrack-Session"])
        with database.transaction() as locked:
            locked.scalar(select(UserSession).where(UserSession.token_sha256 == digest).with_for_update())
            current = {**body, "source_event_id": str(uuid.uuid4()), "barcode": "LOCKED-SESSION"}
            result = client.post("/api/v1/scan-events", json=current, headers=headers)
            assert result.status_code == 201
            assert _history_operator(database, current["source_event_id"]) == (None, None)
        def unavailable(*args, **kwargs):
            raise OperationalError("optional lookup", {}, Exception("unavailable"))
        monkeypatch.setattr(accounts, "current_user", unavailable)
        current = {**body, "source_event_id": str(uuid.uuid4()), "barcode": "NO-OPERATOR-DB"}
        result = client.post("/api/v1/scan-events", json=current, headers={**station, "X-SmartTrack-Session": "x" * 43})
        assert result.status_code == 201
        assert _history_operator(database, current["source_event_id"]) == (None, None)
        def unexpected(*args, **kwargs):
            raise RuntimeError("optional lookup failed")
        monkeypatch.setattr(accounts, "current_user", unexpected)
        current = {**body, "source_event_id": str(uuid.uuid4()), "barcode": "NO-OPERATOR-ERROR"}
        result = client.post("/api/v1/scan-events", json=current, headers={**station, "X-SmartTrack-Session": "x" * 43})
        assert result.status_code == 201
        assert _history_operator(database, current["source_event_id"]) == (None, None)


def test_disabled_setting_and_disabled_history_store_no_operator(setup, make_app):
    from app.application import factory_settings, history_setting

    database, factory, _, _, client, station, body = _recording_scan_setup(setup, make_app)
    with client:
        headers = _login_headers(client, station, "operator")
        result = client.post("/api/v1/scan-events", json=body, headers=headers)
        assert result.status_code == 201
        assert _history_operator(database, body["source_event_id"]) == (None, None)
        factory_settings.set_operator_recording(database, factory.id, True)
        history_setting.set_history_setting(database, enabled=False)
        next_scan = {**body, "source_event_id": str(uuid.uuid4()), "barcode": "HISTORY-OFF"}
        result = client.post("/api/v1/scan-events", json=next_scan, headers=headers)
        assert result.status_code == 201 and result.json()["history_recorded"] is False
        assert _history_operator(database, next_scan["source_event_id"]) is None


def test_replay_preserves_first_operator_after_user_and_setting_change(setup, make_app):
    from app.application import factory_settings

    database, factory, operator, _, client, station, body = _recording_scan_setup(setup, make_app)
    factory_settings.set_operator_recording(database, factory.id, True)
    with client:
        first_headers = _login_headers(client, station, "operator")
        second_headers = _login_headers(client, station, "admin")
        first = client.post("/api/v1/scan-events", json=body, headers=first_headers)
        assert first.status_code == 201
        factory_settings.set_operator_recording(database, factory.id, False)
        replay = client.post("/api/v1/scan-events", json=body, headers=second_headers)
        assert replay.status_code == 200 and replay.json()["replayed"] is True
        assert {k: v for k, v in first.json().items() if k != "replayed"} == {
            k: v for k, v in replay.json().items() if k != "replayed"
        }
    assert _history_operator(database, body["source_event_id"]) == (operator.id, operator.username)


def test_builtin_super_creates_once_and_records_audit(clean_database):
    import secrets
    from app.domain import accounts as rules

    ephemeral = secrets.token_urlsafe(32)
    digest = rules.hash_password(ephemeral)
    accounts.ensure_builtin_super(clean_database, "super", digest)
    token, actor = accounts.login(clean_database, "super", ephemeral)
    assert token and actor.role == "SUPER" and actor.display_name == "Super"
    with clean_database.session() as session:
        rows = session.scalars(select(AuditEvent).where(AuditEvent.actor_username == "built-in")).all()
        assert len(rows) == 1 and rows[0].action == "user_created" and rows[0].target_id == actor.id
        assert rows[0].factory_id is None


def test_builtin_super_never_replaces_existing_account(clean_database):
    import secrets
    from app.domain import accounts as rules

    existing = secrets.token_urlsafe(32)
    proposed = secrets.token_urlsafe(32)
    accounts.management_super_set(clean_database, "existing", existing)
    accounts.ensure_builtin_super(clean_database, "replacement", rules.hash_password(proposed))
    token, actor = accounts.login(clean_database, "existing", existing)
    assert token and actor.username == "existing"
    with clean_database.session() as session:
        assert len(session.scalars(select(UserAccount).where(UserAccount.role == "SUPER")).all()) == 1
        assert not session.scalars(select(AuditEvent).where(AuditEvent.actor_username == "built-in")).all()


def test_builtin_super_rejects_invalid_configuration_and_conflicts(clean_database):
    import secrets
    from app.domain import accounts as rules

    ephemeral = secrets.token_urlsafe(32)
    digest = rules.hash_password(ephemeral)
    for invalid in ("bad-format", digest.replace("$600000$", "$1$"),
                    digest.replace("pbkdf2_sha256", "unknown"), digest + "$extra"):
        accounts.ensure_builtin_super(clean_database, "super", invalid)
    accounts.ensure_builtin_super(clean_database, "1invalid", digest)
    factory = product_configuration.create_factory(clean_database, code="COLLISION", name="Collision")
    with clean_database.transaction() as session:
        session.add(UserAccount(id=uuid.uuid4(), username="occupied", username_key="occupied", display_name="Occupied",
                                role="OPERATOR", factory_id=factory.id, password_hash=digest))
    accounts.ensure_builtin_super(clean_database, "occupied", digest)
    with clean_database.session() as session:
        assert session.scalar(select(UserAccount.id).where(UserAccount.role == "SUPER")) is None
        assert not session.scalars(select(AuditEvent).where(AuditEvent.actor_username == "built-in")).all()


def test_builtin_super_startup_survives_unreachable_database(make_app, monkeypatch):
    import secrets
    from app.domain import accounts as rules, builtin_super
    from tests.database_support import unreachable_database_url

    ephemeral = secrets.token_urlsafe(32)
    monkeypatch.setattr(builtin_super, "BUILTIN_SUPER_PASSWORD_HASH", rules.hash_password(ephemeral))
    messages = []
    monkeypatch.setattr("app.main.logger.warning", lambda message, **kwargs: messages.append((message, kwargs)))
    app = make_app(environment="production", installation_id="synthetic-builtin-super", database_url=unreachable_database_url())
    with loopback_client(app) as client:
        assert client.get("/api/v1/health").status_code == 200
    assert any(message == "Built-in SUPER could not be checked" for message, _ in messages)
    safe_logs = all(ephemeral not in str(item) for item in messages)
    assert safe_logs
    calls = []
    monkeypatch.setattr(accounts, "ensure_builtin_super", lambda *args: calls.append(True))
    for environment in ("test", "development"):
        with loopback_client(make_app(environment=environment, database_url=unreachable_database_url())) as client:
            assert client.get("/api/v1/health").status_code == 200
    assert not calls
