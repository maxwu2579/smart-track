"""License format and state tests use ephemeral keys and synthetic data."""
import os
import struct
from datetime import UTC, datetime, timedelta

import pytest
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey

from app.application import license as application
from app.domain import license as rules
from app.infrastructure.machine_id import get_machine_id
from app.infrastructure.models import LicenseState


def sign(duration=7):
    private = Ed25519PrivateKey.generate()
    public = private.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
    payload = struct.pack(">B8s8sHH", 1, os.urandom(8), os.urandom(8), 40, duration)
    signature = private.sign(rules.LICENSE_DOMAIN + payload)
    return payload, signature, public


def test_license_text_round_trip_and_separators():
    payload, signature, public = sign()
    original = rules.format_key(payload, signature)
    parsed = rules.parse_key(original.lower().replace("-", " \n"))
    assert parsed.payload == payload and parsed.signature == signature
    assert rules.verify_key(parsed, public)
    assert rules.parse_key(original.replace("-", "")).payload == payload


def test_signature_tampering_and_invalid_duration():
    payload, signature, public = sign()
    _, _, wrong_public = sign()
    assert not rules.verify_key(rules.parse_key(rules.format_key(payload, signature)), wrong_public)
    edited = payload[:3] + bytes([payload[3] ^ 1]) + payload[4:]
    assert not rules.verify_key(rules.parse_key(rules.format_key(edited, signature)), public)
    with pytest.raises(rules.InvalidLicenseKey):
        rules.parse_key(rules.format_key(payload[:-2] + (4).to_bytes(2, "big"), signature))
    with pytest.raises(rules.InvalidLicenseKey):
        rules.parse_key("not a license")


def test_machine_id_known_value_and_unavailable():
    machine = get_machine_id(lambda: "01234567-89AB-CDEF-0123-456789ABCDEF")
    assert rules.format_machine_id(machine) == "07CD-1B23-8DF7-20C7"
    assert get_machine_id(lambda: None) is None


def test_status_decisions_and_clock_boundary():
    now = datetime(2026, 11, 4, tzinfo=UTC)
    machine = bytes(8)
    state = LicenseState(id=1, updated_at=now, last_seen_at=now)
    expires = None
    def name():
        return application._view(state, now, machine, True, False, expires)["state"]
    assert name() == "none"
    expires = now + timedelta(days=3)
    assert name() == "active"
    expires -= timedelta(microseconds=1)
    assert name() == "expiring"
    expires = now
    assert name() == "expired"
    state.last_seen_at = now + timedelta(hours=24, seconds=1)
    assert name() == "clock_problem"
    assert application._view(state, now, machine, False, False)["state"] == "not_configured"
    assert application._view(state, now, None, True, False)["state"] == "machine_id_unavailable"


def _signed_row(private, machine, issued, duration, key_id=None):
    from types import SimpleNamespace
    key_id = key_id or os.urandom(8)
    payload = struct.pack(">B8s8sHH", 1, key_id, machine, issued, duration)
    return SimpleNamespace(key_id=key_id, machine=machine, issued_day=issued, duration_days=duration,
                           signature=private.sign(rules.LICENSE_DOMAIN + payload))


def test_effective_expiry_orders_and_accumulates_valid_keys():
    private = Ed25519PrivateKey.generate()
    public = private.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
    machine = os.urandom(8)
    first = _signed_row(private, machine, 10, 7)
    second = _signed_row(private, machine, 12, 30)
    expiry, newest = rules.effective_expiry([second, first], public, machine)
    assert expiry == datetime(2026, 1, 12, tzinfo=UTC) + timedelta(days=37)
    assert newest == 12


def test_effective_expiry_restarts_at_new_issue_date_after_expiry():
    private = Ed25519PrivateKey.generate()
    public = private.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
    machine = os.urandom(8)
    expiry, newest = rules.effective_expiry([_signed_row(private, machine, 1, 7), _signed_row(private, machine, 60, 3)], public, machine)
    assert expiry == datetime(2026, 1, 2, tzinfo=UTC) + timedelta(days=63)
    assert newest == 60


def test_effective_expiry_ignores_invalid_foreign_and_duplicate_rows():
    from types import SimpleNamespace
    private = Ed25519PrivateKey.generate()
    public = private.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
    machine = os.urandom(8)
    good = _signed_row(private, machine, 12, 7)
    foreign = _signed_row(private, os.urandom(8), 100, 365)
    corrupt = SimpleNamespace(**vars(good))
    corrupt.duration_days = 365
    expiry, newest = rules.effective_expiry([good, good, foreign, corrupt], public, machine)
    assert expiry == datetime(2026, 1, 2, tzinfo=UTC) + timedelta(days=19)
    assert newest == 12


def test_signed_issue_day_sets_clock_lower_bound():
    state = LicenseState(id=1, updated_at=datetime(2026, 1, 1, tzinfo=UTC), last_seen_at=None)
    machine = bytes(8)
    lower = datetime(2026, 1, 10, tzinfo=UTC)
    assert application._view(state, lower - timedelta(microseconds=1), machine, True, True,
                             lower + timedelta(days=7), 10)["state"] == "clock_problem"
    assert application._view(state, lower, machine, True, True, lower + timedelta(days=7), 10)["state"] == "active"
