"""Offline license integration tests use only guarded disposable PostgreSQL."""
import base64
import os
import struct
from concurrent.futures import ThreadPoolExecutor
from datetime import UTC, datetime, timedelta

import pytest
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from sqlalchemy import func, select, text

from app.application import accounts, license as service
from app.domain import license as rules, license_public_key
from app.infrastructure.models import AuditEvent, LicenseKeyRecord, LicenseState
from tests.database_support import TEST_DATABASE_URL
from tests.test_accounts_integration import setup, _production_client, _login_headers, PASSWORD

pytestmark = pytest.mark.skipif(not TEST_DATABASE_URL, reason="STV2_TEST_DATABASE_URL is not set")


@pytest.fixture
def signer(monkeypatch):
    private = Ed25519PrivateKey.generate()
    public = private.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
    monkeypatch.setattr(license_public_key, "LICENSE_PUBLIC_KEY", base64.b64encode(public).decode("ascii"))
    def make(now, machine, duration=7, *, issued=None, key_id=None):
        day = ((issued or now).date() - rules.EPOCH).days
        payload = struct.pack(">B8s8sHH", 1, key_id or os.urandom(8), machine, day, duration)
        return rules.format_key(payload, private.sign(rules.LICENSE_DOMAIN + payload))
    return make


def test_apply_and_renew_from_existing_or_expired_date(clean_database, signer):
    now = datetime(2026, 11, 4, 12, tzinfo=UTC)
    machine = os.urandom(8)
    first = service.apply_key(clean_database, signer(now, machine), None, None, now, machine)
    midnight = now.replace(hour=0, minute=0, second=0, microsecond=0)
    assert first["expires_at"] == midnight + timedelta(days=8)
    second = service.apply_key(clean_database, signer(now, machine, 30), None, None, now, machine)
    assert second["expires_at"] == midnight + timedelta(days=38)
    later = now + timedelta(days=40)
    third = service.apply_key(clean_database, signer(later, machine, 3), None, None, later, machine)
    assert third["expires_at"] == later.replace(hour=0) + timedelta(days=4)
    with clean_database.session() as session:
        records = session.scalars(select(LicenseKeyRecord).order_by(LicenseKeyRecord.applied_at)).all()
        assert len(records) == 3 and all(len(row.signature) == 64 for row in records)
        assert len(session.scalars(select(AuditEvent).where(AuditEvent.action == "license_applied")).all()) == 3


def test_replay_machine_date_and_invalid_signature_are_refused(clean_database, signer):
    now = datetime(2026, 11, 4, tzinfo=UTC)
    machine = os.urandom(8)
    key = signer(now, machine)
    service.apply_key(clean_database, key, None, None, now, machine)
    cases = [(key, "license_key_used"), (signer(now, os.urandom(8)), "license_wrong_machine"),
             (signer(now, machine, issued=now - timedelta(days=15)), "license_key_stale"),
             (signer(now, machine, issued=now + timedelta(days=2)), "license_key_stale"),
             ("invalid", "invalid_license_key")]
    for value, code in cases:
        with pytest.raises(service.LicenseError) as exc:
            service.apply_key(clean_database, value, None, None, now, machine)
        assert exc.value.code == code
        assert value not in str(exc.value)
    assert service.apply_key(clean_database, signer(now, machine, issued=now - timedelta(days=14)),
                             None, None, now, machine)["state"] == "active"


def test_clock_rollback_is_monotonic_and_refuses_renewal(clean_database, signer):
    now = datetime(2026, 11, 4, tzinfo=UTC)
    machine = os.urandom(8)
    service.apply_key(clean_database, signer(now, machine), None, None, now, machine)
    future = now + timedelta(days=4)
    service.status(clean_database, future, machine)
    current = service.status(clean_database, now, machine)
    assert current["state"] == "clock_problem"
    with pytest.raises(service.LicenseError) as exc:
        service.apply_key(clean_database, signer(now, machine), None, None, now, machine)
    assert exc.value.code == "license_clock_problem"
    with clean_database.session() as session:
        assert session.get(LicenseState, 1).last_seen_at == future
    # The management command accepts the corrected clock again; the expiry is untouched.
    service.management_clock_reset(clean_database, now)
    assert service.status(clean_database, now, machine)["state"] in ("active", "expiring")
    service.apply_key(clean_database, signer(now, machine), None, None, now, machine)
    with clean_database.session() as session:
        assert session.scalar(select(func.count()).select_from(AuditEvent).where(AuditEvent.action == "license_clock_reset")) == 1
    rollback = now - timedelta(days=2)
    service.management_clock_reset(clean_database, rollback)
    assert service.status(clean_database, rollback, machine)["state"] == "clock_problem"
    with pytest.raises(service.LicenseError) as exc:
        service.apply_key(clean_database, signer(rollback, machine), None, None, rollback, machine)
    assert exc.value.code == "license_clock_problem"


def test_concurrent_replay_is_serialized(clean_database, signer):
    now = datetime(2026, 11, 4, tzinfo=UTC)
    machine = os.urandom(8)
    key = signer(now, machine)
    def apply():
        try:
            service.apply_key(clean_database, key, None, None, now, machine)
            return "ok"
        except service.LicenseError as exc:
            return exc.code
    with ThreadPoolExecutor(max_workers=2) as pool:
        assert sorted(pool.map(lambda _: apply(), range(2))) == ["license_key_used", "ok"]


def test_api_role_and_no_code_in_audit_or_response(setup, make_app, signer, monkeypatch, caplog):
    import app.api.license as api
    database, factory, _, supervisor, _ = setup
    accounts.create_user(database, supervisor, factory.id, "admin", "Admin", "FACTORY_ADMIN", PASSWORD)
    machine = os.urandom(8)
    monkeypatch.setattr(api, "get_machine_id", lambda: machine)
    client, station = _production_client(setup, make_app)
    caplog.set_level("INFO")
    with client:
        operator = _login_headers(client, station, "operator")
        admin = _login_headers(client, station, "admin")
        key = signer(datetime.now(UTC), machine)
        assert client.get("/api/v1/license", headers=operator).json()["enforced"] is True
        assert client.post("/api/v1/license/keys", headers=operator, json={"key": key}).status_code == 403
        result = client.post("/api/v1/license/keys", headers=admin, json={"key": key})
        assert result.status_code == 200 and result.json()["state"] == "active"
        assert key not in result.text
        bad = client.post("/api/v1/license/keys", headers=admin, json={"key": key, key: True})
        assert bad.status_code == 422 and key not in bad.text
    with database.session() as session:
        events = session.scalars(select(AuditEvent).where(AuditEvent.action == "license_applied")).all()
        assert len(events) == 1 and events[0].details == {"duration_days": 7}
        assert events[0].actor_username == "admin" and events[0].factory_id == factory.id
        assert key not in str(events[0].details)
    assert all(key not in str(record.__dict__) for record in caplog.records)


def test_license_status_does_not_block_station_scans(setup, make_app, signer, monkeypatch):
    import uuid
    import app.api.license as api
    from tests.test_accounts_integration import _recording_scan_setup

    database, _, _, _, client, station, body = _recording_scan_setup(setup, make_app)
    machine = os.urandom(8)
    monkeypatch.setattr(api, "get_machine_id", lambda: machine)
    now = datetime.now(UTC)
    with client:
        first = client.post("/api/v1/scan-events", json=body, headers=station)
        assert first.status_code == 201
        assert service.status(database, now, machine, enforced=True)["state"] == "none"
        expired = signer(now, machine, issued=now - timedelta(days=14))
        assert service.apply_key(database, expired, None, None, now, machine, enforced=True)["state"] == "expired"
        assert service.status(database, now, machine, enforced=True)["state"] == "expired"
        later = {**body, "source_event_id": str(uuid.uuid4()), "barcode": "UNLICENSED-SCAN-2"}
        assert client.post("/api/v1/scan-events", json=later, headers=station).status_code == 201
        assert client.get("/api/v1/history-setting", headers=station).status_code == 200


def test_tampered_signed_record_is_ignored_and_warned(clean_database, signer, caplog):
    now = datetime(2026, 11, 4, tzinfo=UTC)
    machine = os.urandom(8)
    first = service.apply_key(clean_database, signer(now, machine, 7), None, None, now, machine)
    second_key = signer(now, machine, 30)
    second = service.apply_key(clean_database, second_key, None, None, now, machine)
    identifier = rules.parse_key(second_key).key_id
    with clean_database.transaction() as session:
        session.execute(text("UPDATE license_keys SET duration_days = 365, issued_day = issued_day + 1 WHERE key_id = :key"), {"key": identifier})
    caplog.set_level("WARNING", logger="smarttrack.license")
    observed = service.status(clean_database, now, machine)
    assert observed["expires_at"] == first["expires_at"]
    assert observed["expires_at"] < second["expires_at"]
    assert any(record.getMessage() == "Invalid license records were ignored" for record in caplog.records)
    assert all(second_key not in str(record.__dict__) for record in caplog.records)


def test_forged_signature_record_does_not_extend_expiry(clean_database, signer):
    now = datetime(2026, 11, 4, tzinfo=UTC)
    machine = os.urandom(8)
    expected = service.apply_key(clean_database, signer(now, machine), None, None, now, machine)["expires_at"]
    with clean_database.transaction() as session:
        session.add(LicenseKeyRecord(key_id=os.urandom(8), machine=machine, issued_day=(now.date() - rules.EPOCH).days,
                                     duration_days=365, signature=os.urandom(64), applied_at=now))
    assert service.status(clean_database, now, machine)["expires_at"] == expected
