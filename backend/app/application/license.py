"""Offline license application, renewal and clock tracking."""
import base64
import binascii
import logging
from datetime import UTC, datetime, time, timedelta
from typing import Any

from sqlalchemy import select
from sqlalchemy.dialects.postgresql import insert

from app.application.accounts import record_audit
from app.domain import license as rules, license_public_key
from app.infrastructure.database import Database
from app.infrastructure.models import LicenseKeyRecord, LicenseState, UserAccount

logger = logging.getLogger("smarttrack.license")


class LicenseError(Exception):
    """A fixed, safe error; never includes the submitted code."""
    def __init__(self, code: str, status: int = 422) -> None:
        self.code = code
        self.status = status
        super().__init__({
            "not_configured": "License verification is not configured.",
            "machine_id_unavailable": "Machine ID is unavailable.",
            "invalid_license_key": "Invalid license key.",
            "license_wrong_machine": "This license key belongs to another machine.",
            "license_key_stale": "This license key is outside its permitted issue period.",
            "license_key_used": "This license key has already been used.",
            "license_clock_problem": "The system clock has moved backwards. Correct it before applying a license.",
        }.get(code, "License request could not be completed."))


def _public_key() -> bytes | None:
    configured = license_public_key.LICENSE_PUBLIC_KEY
    if not isinstance(configured, str):
        return None
    try:
        value = base64.b64decode(configured, validate=True)
        return value if len(value) == 32 else None
    except (ValueError, binascii.Error):
        return None


def _machine_available(machine: bytes | None) -> bool:
    return isinstance(machine, bytes) and len(machine) == 8


def _locked_state(session: Any, now: datetime) -> LicenseState:
    # Create before locking; ON CONFLICT makes the first concurrent requests serialize.
    session.execute(insert(LicenseState).values(id=1, updated_at=now).on_conflict_do_nothing(index_elements=["id"]))
    return session.scalar(select(LicenseState).where(LicenseState.id == 1).with_for_update())


def _clock_problem(now: datetime, last_seen: datetime | None, newest_issued_day: int | None = None) -> bool:
    signed_lower_bound = (datetime.combine(rules.EPOCH, time.min, tzinfo=UTC) + timedelta(days=newest_issued_day - 1)
                          if newest_issued_day is not None else None)
    return (last_seen is not None and now < last_seen - timedelta(hours=24)
            or signed_lower_bound is not None and now < signed_lower_bound)


def _effective(session: Any, public_key: bytes | None, machine: bytes | None) -> tuple[datetime | None, int | None]:
    """Report invalid rows without logging license material, then compute signed expiry."""
    if public_key is None or not _machine_available(machine):
        return None, None
    rows = session.scalars(select(LicenseKeyRecord)).all()
    valid, invalid = rules.authenticated_keys(rows, public_key, machine)
    if invalid:
        logger.warning("Invalid license records were ignored", extra={"fields": {"invalid_count": invalid}})
    return rules.effective_expiry(valid, public_key, machine)


def _view(state: LicenseState, now: datetime, machine: bytes | None, configured: bool, enforced: bool,
          expires: datetime | None = None, newest_issued_day: int | None = None) -> dict[str, Any]:
    if not configured:
        name = "not_configured"
    elif not _machine_available(machine):
        name = "machine_id_unavailable"
    elif _clock_problem(now, state.last_seen_at, newest_issued_day):
        name = "clock_problem"
    elif expires is None:
        name = "none"
    elif now >= expires:
        name = "expired"
    elif expires - now < timedelta(days=3):
        name = "expiring"
    else:
        name = "active"
    days_left = max(0, (expires - now).days) if expires is not None else None
    return {"machine_id": rules.format_machine_id(machine) if _machine_available(machine) else None,
            "state": name, "expires_at": expires, "days_left": days_left, "enforced": enforced}


def status(database: Database, now: datetime, machine: bytes | None, *, enforced: bool = False) -> dict[str, Any]:
    """Recalculate signed expiry and monotonically advance the recorded clock."""
    now = now.astimezone(UTC)
    public_key = _public_key()
    with database.transaction() as session:
        state = _locked_state(session, now)
        expires, newest = _effective(session, public_key, machine)
        result = _view(state, now, machine, public_key is not None, enforced, expires, newest)
        if state.last_seen_at is None or now > state.last_seen_at:
            state.last_seen_at = now
        state.updated_at = now
        return result


def management_clock_reset(database: Database, now: datetime) -> None:
    """Accept the current system time again after the clock was set far ahead and then corrected.

    A Windows administrator runs this through the management command; the license expiry is unchanged.
    """
    now = now.astimezone(UTC)
    with database.transaction() as session:
        state = _locked_state(session, now)
        state.last_seen_at = now
        state.updated_at = now
        record_audit(session, "license_clock_reset", username="management-command")


def apply_key(database: Database, text: str, actor: UserAccount | None, station: Any,
              now: datetime, machine: bytes | None, *, enforced: bool = False) -> dict[str, Any]:
    """Verify and atomically apply one code; never persist or log the code."""
    now = now.astimezone(UTC)
    public_key = _public_key()
    if public_key is None:
        raise LicenseError("not_configured")
    if not _machine_available(machine):
        raise LicenseError("machine_id_unavailable")
    try:
        key = rules.parse_key(text)
    except rules.InvalidLicenseKey:
        raise LicenseError("invalid_license_key") from None
    if not rules.verify_key(key, public_key):
        raise LicenseError("invalid_license_key")
    if key.machine != machine:
        raise LicenseError("license_wrong_machine")
    today = now.date()
    if key.issued_date > today + timedelta(days=1) or today > key.issued_date + timedelta(days=14):
        raise LicenseError("license_key_stale")
    with database.transaction() as session:
        state = _locked_state(session, now)
        if session.get(LicenseKeyRecord, key.key_id) is not None:
            raise LicenseError("license_key_used")
        _, newest = _effective(session, public_key, machine)
        if _clock_problem(now, state.last_seen_at, newest):
            raise LicenseError("license_clock_problem")
        session.add(LicenseKeyRecord(key_id=key.key_id, machine=key.machine, issued_day=key.issued_day,
            duration_days=key.duration_days, signature=key.signature, applied_at=now,
            applied_by_user_id=actor.id if actor else None, applied_by_username=actor.username if actor else None))
        session.flush()
        expires, newest = _effective(session, public_key, machine)
        if state.last_seen_at is None or now > state.last_seen_at:
            state.last_seen_at = now
        state.updated_at = now
        record_audit(session, "license_applied", actor=actor, station=station,
            factory_id=station.factory_id if station else (actor.factory_id if actor else None),
            details={"duration_days": key.duration_days})
        return _view(state, now, machine, True, enforced, expires, newest)
