"""Audit API tests against the guarded disposable database."""
import json
import uuid

import pytest
from sqlalchemy import select, func

from app.application import accounts
from app.infrastructure.models import AuditEvent
from tests.database_support import TEST_DATABASE_URL
from tests.test_accounts_integration import PASSWORD, setup, _production_client, _login_headers

pytestmark = pytest.mark.skipif(not TEST_DATABASE_URL, reason="STV2_TEST_DATABASE_URL is not set")


def count(database):
    with database.session() as session:
        return session.scalar(select(func.count()).select_from(AuditEvent))


def test_anonymous_stop_and_operator_start(setup, make_app):
    database, factory, _, _, operator = setup
    client, station = _production_client(setup, make_app)
    with client:
        body = {"factory_id": str(factory.id), "action": "production_stopped", "details": {}}
        assert client.post("/api/v1/audit-events", headers=station, json=body).status_code == 204
        headers = _login_headers(client, station, "operator")
        body.update(action="production_started", details={"product_code": "P-LIVE", "batch_code": "B-1", "session": 3})
        assert client.post("/api/v1/audit-events", headers=headers, json=body).status_code == 204
        setting = {"factory_id": str(factory.id), "action": "settings_changed",
                   "details": {"area": "camera", "fields": "Host,Port,ImagePreview.Folder"}}
        assert client.post("/api/v1/audit-events", headers=headers, json=setting).status_code == 204
    with database.session() as session:
        events = session.scalars(select(AuditEvent).where(AuditEvent.action.in_(["production_started", "production_stopped"]))).all()
        by_action = {event.action: event for event in events}
        assert by_action["production_stopped"].actor_user_id is None
        assert by_action["production_stopped"].actor_username is None
        assert by_action["production_started"].actor_user_id == operator.id
        assert by_action["production_started"].actor_username == "operator"


def test_invalid_reports_do_not_write_or_echo_secrets(setup, make_app):
    database, factory, *_ = setup
    client, station = _production_client(setup, make_app)
    with client:
        headers = _login_headers(client, station, "operator")
        token = headers["X-SmartTrack-Session"]
        original = count(database)
        body = {"factory_id": str(factory.id), "action": "settings_changed", "details": {}}
        cases = [{**body, "action": "unknown"}, {**body, "action": []}, {**body, "details": {f"key{i}": i for i in range(11)}},
                 {**body, "details": {"key": []}}, {**body, "details": {"value": PASSWORD}}, {**body, "details": {"key": "x" * 201}},
                 {**body, "details": {"key": "e\u0301"}}, {**body, "details": {"key": "x\n"}},
                 {**body, "details": {"Bad": "x"}}, {**body, "details": {"password": PASSWORD}},
                 {**body, "details": {"value": token}}, {**body, "details": {"value": station["Authorization"]}},
                 {**body, "extra": PASSWORD}, {**body, PASSWORD: "x"},
                 {**body, "details": {"value": "stv2s_" + "a" * 43}},
                 {**body, "details": {"area": "camera", "note": "x"}}, {**body, "details": {"area": "wifi"}},
                 {**body, "details": {"area": "camera", "fields": "Host, Port"}},
                 {**body, "action": "production_started", "details": {"product_code": PASSWORD + " "}},
                 {**body, "action": "production_started", "details": {"batch_code": token}},
                 {**body, "action": "production_started", "details": {"session": True}}]
        for case in cases:
            result = client.post("/api/v1/audit-events", headers=headers, json=case)
            assert result.status_code == 422
            assert PASSWORD not in result.text and token not in result.text
            if case.get("action") in ("unknown", []):
                assert result.json()["error_code"] == "invalid_audit_event"
        assert count(database) == original


def test_product_switched_report_is_recorded(setup, make_app):
    database, factory, *_ = setup
    client, station = _production_client(setup, make_app)
    with client:
        for unlocked in (False, True):
            details = {"from_product_code": "P-OLD", "to_product_code": "P-NEW",
                       "batch_code": "B-1", "unlocked": unlocked}
            assert client.post("/api/v1/audit-events", headers=station,
                json={"factory_id": str(factory.id), "action": "product_switched", "details": details}).status_code == 204
    with database.session() as session:
        events = session.scalars(select(AuditEvent).where(AuditEvent.action == "product_switched")).all()
        assert len(events) == 2
        assert {event.details["unlocked"] for event in events} == {False, True}
        assert all(event.details["from_product_code"] == "P-OLD"
                   and event.details["to_product_code"] == "P-NEW"
                   and event.details["batch_code"] == "B-1" for event in events)


def test_product_switched_invalid_details_are_refused(setup, make_app):
    database, factory, *_ = setup
    client, station = _production_client(setup, make_app)
    with client:
        original = count(database)
        valid = {"from_product_code": "P-OLD", "to_product_code": "P-NEW", "unlocked": False}
        cases = [{key: value for key, value in valid.items() if key != required}
                 for required in ("from_product_code", "to_product_code")]
        cases.extend({**valid, "unlocked": value} for value in (0, 1, "true", None, [], {}))
        for details in cases:
            assert client.post("/api/v1/audit-events", headers=station,
                json={"factory_id": str(factory.id), "action": "product_switched", "details": details}).status_code == 422
        assert count(database) == original


def test_factory_scope_and_dev_missing_factory(setup, make_app):
    database, factory, other, *_ = setup
    client, station = _production_client(setup, make_app)
    with client:
        response = client.post("/api/v1/audit-events", headers=station,
            json={"factory_id": str(other.id), "action": "production_stopped", "details": {}})
        assert response.status_code == 404
    from tests.conftest import loopback_client
    with loopback_client(make_app(database_url=TEST_DATABASE_URL)) as dev:
        assert dev.post("/api/v1/audit-events", json={"factory_id": str(uuid.uuid4()),
                        "action": "production_stopped", "details": {}}).status_code == 404


def test_admin_list_pagination_and_secrets(setup, make_app):
    database, factory, other, supervisor, _ = setup
    accounts.create_user(database, supervisor, factory.id, "admin", "Admin", "FACTORY_ADMIN", PASSWORD)
    client, station = _production_client(setup, make_app)
    with client:
        operator = _login_headers(client, station, "operator")
        admin = _login_headers(client, station, "admin")
        path = f"/api/v1/factories/{factory.id}/audit-events"
        assert client.get(path, headers=operator).status_code == 403
        assert client.get(f"/api/v1/factories/{other.id}/audit-events", headers=admin).status_code == 404
        assert client.put(f"/api/v1/factories/{factory.id}/operator-recording", headers=admin, json={"enabled": True}).status_code == 200
        assert client.post("/api/v1/audit-events", headers=station,
            json={"factory_id": str(factory.id), "action": "production_stopped", "details": {}}).status_code == 204
        items, cursor = [], None
        while True:
            params = {"limit": 2}
            if cursor:
                params["before"] = cursor
            result = client.get(path, headers=admin, params=params)
            assert result.status_code == 200
            items.extend(result.json()["items"])
            cursor = result.json()["next"]
            if cursor is None:
                break
        assert {"login", "setting_changed", "production_stopped"} <= {item["action"] for item in items}
        keys = [(item["occurred_at"], item["id"]) for item in items]
        assert keys == sorted(keys, reverse=True) and len(keys) == len(set(keys))
        assert any(item["target_username"] == "operator" for item in items if item["target_type"] == "user")
        dump = json.dumps(items)
        for secret in (PASSWORD, admin["X-SmartTrack-Session"], operator["X-SmartTrack-Session"], station["Authorization"].split()[1]):
            assert secret not in dump
        assert client.get(path, headers=admin, params={"before": "invalid"}).status_code == 422
        filtered = client.get(path, headers=admin, params={"action": "production_stopped"}).json()["items"]
        assert len(filtered) == 1 and filtered[0]["action"] == "production_stopped"
