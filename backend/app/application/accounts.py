"""Account and session operations. Audit rows and changes share transactions."""
import base64
import binascii
import hashlib
import logging
import math
import secrets
import uuid
from datetime import UTC, datetime, timedelta

from sqlalchemy import select, text, update
from sqlalchemy.exc import IntegrityError

from app.domain import accounts as rules
from app.infrastructure.models import AuditEvent, Factory, UserAccount, UserSession

logger = logging.getLogger("smarttrack.accounts")


class AccountError(Exception):
    def __init__(self, code: str, status: int = 400, *, seconds: int | None = None):
        self.code, self.status, self.seconds = code, status, seconds
        super().__init__({
            "invalid_login": "Invalid username or password.", "account_locked": "Account is locked.",
            "session_required": "A valid session is required.", "role_required": "This role is not permitted.",
            "export_not_permitted": "History export is not enabled for this account.",
            "not_found": "Not found.", "wrong_password": "The current password is incorrect.", "stale_version": "The account was changed elsewhere.",
            "invalid_account": "Invalid account details.", "duplicate_username": "Username is already in use.",
        }.get(code, "Account operation refused."))


# A well-formed hash that matches no password: unknown usernames cost the same PBKDF2 work
# as wrong passwords, so the response time does not reveal which usernames exist.
_NO_MATCH_HASH = "pbkdf2_sha256${}${}${}".format(rules.ITERATIONS, "A" * 22 + "==", "A" * 43 + "=")
# Sessions are refreshed at most once a minute, not on every request.
_REFRESH_AFTER = timedelta(minutes=1)


def _now():
    return datetime.now(UTC)


def record_audit(session, action, *, actor=None, station=None, factory_id=None, target=None, details=None, username=None):
    session.add(AuditEvent(id=uuid.uuid4(), action=action, factory_id=factory_id,
        station_id=station.station_id if station else None, actor_user_id=actor.id if actor else None,
        actor_username=actor.username if actor else username, target_type="user" if target else None,
        target_id=target.id if target else None, details=details or {}))



def _valid_builtin_hash(value: object) -> bool:
    """Check the exact format and work-factor bounds accepted by verify_password."""
    if not isinstance(value, str):
        return False
    try:
        algorithm, iterations, salt, digest = value.split("$")
        if algorithm != "pbkdf2_sha256" or not iterations.isascii() or not iterations.isdecimal():
            return False
        count = int(iterations)
        return (600_000 <= count <= 10_000_000
                and len(base64.b64decode(salt, validate=True)) == 16
                and len(base64.b64decode(digest, validate=True)) == 32)
    except (ValueError, TypeError, OverflowError, binascii.Error):
        return False


def ensure_builtin_super(database, username: str, password_hash: str | None) -> None:
    """Create the configured SUPER and its audit record only if none already exists."""
    if password_hash is None:
        logger.warning("Built-in SUPER is not configured", extra={"fields": {"operation": "builtin_super"}})
        return
    try:
        with database.transaction() as session:
            if session.scalar(select(UserAccount.id).where(UserAccount.role == "SUPER").limit(1)) is not None:
                return
            if not rules.valid_username(username) or not _valid_builtin_hash(password_hash):
                logger.warning("Built-in SUPER configuration is invalid", extra={"fields": {"operation": "builtin_super"}})
                return
            row = UserAccount(id=uuid.uuid4(), username=username, username_key=username.lower(),
                              display_name="Super", role="SUPER", password_hash=password_hash)
            session.add(row)
            session.flush()
            record_audit(session, "user_created", username="built-in", target=row)
    except IntegrityError:
        logger.warning("Built-in SUPER could not be created", extra={"fields": {"operation": "builtin_super"}})

def _digest(token):
    return hashlib.sha256(token.encode("ascii")).hexdigest()


def _valid_input(username, display_name, password):
    if not rules.valid_username(username) or not rules.valid_password(password):
        raise AccountError("invalid_account", 422)
    if not isinstance(display_name, str) or not 1 <= len(display_name) <= 64 or not display_name.strip() or any(ord(c) < 32 or ord(c) == 127 for c in display_name):
        raise AccountError("invalid_account", 422)


def login(database, username, password, station=None):
    now = _now()
    outcome = "invalid_login"
    token = None
    user = None
    seconds = None
    # Even malformed usernames must not put the submitted password or NUL into audit storage.
    submitted = username[:64].replace("\x00", "")
    if password and password in submitted:
        submitted = None
    with database.transaction() as session:
        user = session.scalar(select(UserAccount).where(UserAccount.username_key == username.lower()).with_for_update()) if rules.valid_username(username) else None
        factory_id = station.factory_id if station else (user.factory_id if user else None)
        if user is not None and user.active and user.locked_until and user.locked_until > now:
            outcome = "account_locked"
            seconds = max(1, math.ceil((user.locked_until - now).total_seconds()))
            record_audit(session, "login_locked", station=station, factory_id=factory_id, username=submitted)
        elif user is None or not user.active or (station is not None and user.role != "SUPER" and user.factory_id != station.factory_id):
            rules.verify_password(password, _NO_MATCH_HASH)
            record_audit(session, "login_failed", station=station, factory_id=factory_id, username=submitted)
        elif not rules.verify_password(password, user.password_hash):
            if user.locked_until and user.locked_until <= now:
                user.failed_attempts, user.locked_until = 0, None
            user.failed_attempts, user.locked_until = rules.lock_after_failure(user.failed_attempts, now)
            record_audit(session, "login_failed", station=station, factory_id=factory_id, username=submitted)
        else:
            user.failed_attempts, user.locked_until = 0, None
            token = secrets.token_urlsafe(32)
            session.add(UserSession(id=uuid.uuid4(), user_id=user.id, station_id=station.station_id if station else None,
                token_sha256=_digest(token), last_seen_at=now, expires_at=now + timedelta(hours=24)))
            record_audit(session, "login", actor=user, station=station, factory_id=factory_id)
            outcome = "ok"
    if outcome != "ok":
        raise AccountError(outcome, 423 if outcome == "account_locked" else 401, seconds=seconds)
    return token, user


def current_user(database, token, station=None, *, nonblocking=False):
    if not isinstance(token, str) or len(token) != 43 or not token.isascii() or not all(c.isalnum() or c in "-_" for c in token):
        raise AccountError("session_required", 401)
    now = _now()
    with database.transaction() as session:
        if nonblocking:
            # Optional scan attribution must not wait for a locked session row.
            session.execute(text("SET LOCAL statement_timeout = '100ms'"))
        record = session.scalar(
            select(UserSession).where(UserSession.token_sha256 == _digest(token)).with_for_update(nowait=nonblocking)
        )
        if record is None or record.ended_at is not None or record.expires_at <= now or record.station_id != (station.station_id if station else None):
            raise AccountError("session_required", 401)
        user = session.get(UserAccount, record.user_id)
        if user is None or not user.active or (station is not None and user.role != "SUPER" and user.factory_id != station.factory_id):
            raise AccountError("session_required", 401)
        if now - record.last_seen_at >= _REFRESH_AFTER:
            record.last_seen_at = now
            record.expires_at = now + timedelta(hours=24)
    return user, record.id



def optional_scan_operator(database, token, station=None):
    """Best-effort session lookup; an unavailable session never refuses a scan."""
    if not token:
        return None
    try:
        user, _ = current_user(database, token, station, nonblocking=True)
        return user.id, user.username
    except AccountError:
        return None
    except Exception:
        # Attribution is optional; unexpected lookup failures must not reject a scan.
        logger.warning("Optional scan operator lookup unavailable", extra={"fields": {"operation": "scan_operator_lookup"}})
        return None


def _end_sessions(session, user_id, reason, *, except_id=None):
    stmt = update(UserSession).where(UserSession.user_id == user_id, UserSession.ended_at.is_(None))
    if except_id is not None:
        stmt = stmt.where(UserSession.id != except_id)
    session.execute(stmt.values(ended_at=_now(), end_reason=reason))


def logout(database, actor, session_id, station=None):
    with database.transaction() as session:
        record = session.scalar(select(UserSession).where(UserSession.id == session_id).with_for_update())
        if record is None or record.user_id != actor.id or record.ended_at is not None:
            raise AccountError("session_required", 401)
        record.ended_at, record.end_reason = _now(), "logout"
        record_audit(session, "logout", actor=actor, station=station, factory_id=actor.factory_id)


def change_password(database, actor, session_id, current, new, station=None):
    if not rules.valid_password(new):
        raise AccountError("invalid_account", 422)
    with database.transaction() as session:
        row = session.scalar(select(UserAccount).where(UserAccount.id == actor.id).with_for_update())
        if row is None or not row.active:
            raise AccountError("session_required", 401)
        if not rules.verify_password(current, row.password_hash):
            # 403, not 401: the session is still valid and the client must not treat this as a logout.
            raise AccountError("wrong_password", 403)
        row.password_hash = rules.hash_password(new)
        row.password_changed_at = row.updated_at = _now()
        row.version_number += 1
        _end_sessions(session, row.id, "password_changed", except_id=session_id)
        record_audit(session, "password_changed", actor=actor, station=station, factory_id=row.factory_id, target=row)


def _target(session, actor, user_id, *, disabling=False):
    row = session.scalar(select(UserAccount).where(UserAccount.id == user_id).with_for_update())
    if row is None or (actor.role != "SUPER" and row.factory_id != actor.factory_id):
        raise AccountError("not_found", 404)
    if not rules.can_manage(actor, row, disabling=disabling):
        raise AccountError("role_required", 403)
    return row


def create_user(database, actor, factory_id, username, display_name, role, password, can_export_history=False, station=None):
    _valid_input(username, display_name, password)
    if role not in ("FACTORY_ADMIN", "OPERATOR") or (actor is not None and not (actor.role == "SUPER" or (actor.role == "FACTORY_ADMIN" and role == "OPERATOR" and actor.factory_id == factory_id))):
        raise AccountError("role_required", 403)
    try:
        with database.transaction() as session:
            if session.get(Factory, factory_id) is None:
                raise AccountError("not_found", 404)
            row = UserAccount(id=uuid.uuid4(), factory_id=factory_id, username=username, username_key=username.lower(),
                display_name=display_name, role=role, password_hash=rules.hash_password(password),
                can_export_history=can_export_history if role == "OPERATOR" else False)
            session.add(row)
            session.flush()
            record_audit(session, "user_created", actor=actor, username="management-command" if actor is None else None,
                station=station, factory_id=factory_id, target=row)
        return row
    except IntegrityError:
        raise AccountError("duplicate_username", 409) from None


def update_user(database, actor, user_id, expected_version, changes, station=None):
    allowed = {"display_name", "active", "can_export_history"}
    if not changes or not set(changes) <= allowed or ("display_name" in changes and (not isinstance(changes["display_name"], str) or not 1 <= len(changes["display_name"]) <= 64 or not changes["display_name"].strip() or any(ord(c) < 32 or ord(c) == 127 for c in changes["display_name"]))):
        raise AccountError("invalid_account", 422)
    with database.transaction() as session:
        row = _target(session, actor, user_id, disabling=changes.get("active") is False)
        if row.version_number != expected_version:
            raise AccountError("stale_version", 409)
        if row.role != "OPERATOR" and "can_export_history" in changes:
            raise AccountError("invalid_account", 422)
        for key, value in changes.items():
            setattr(row, key, value)
        row.version_number += 1
        row.updated_at = _now()
        if changes.get("active") is False:
            _end_sessions(session, row.id, "disabled")
        record_audit(session, "user_updated", actor=actor, station=station, factory_id=row.factory_id, target=row, details={"fields": sorted(changes)})
    return row


def reset_password(database, actor, user_id, password, station=None):
    if not rules.valid_password(password):
        raise AccountError("invalid_account", 422)
    with database.transaction() as session:
        row = _target(session, actor, user_id)
        row.password_hash = rules.hash_password(password)
        row.password_changed_at = row.updated_at = _now()
        row.failed_attempts, row.locked_until = 0, None
        row.version_number += 1
        _end_sessions(session, row.id, "password_reset")
        record_audit(session, "password_reset", actor=actor, station=station, factory_id=row.factory_id, target=row)


def list_users(database, actor, factory_id):
    if actor.role != "SUPER" and actor.factory_id != factory_id:
        raise AccountError("not_found", 404)
    if actor.role not in ("SUPER", "FACTORY_ADMIN"):
        raise AccountError("role_required", 403)
    with database.session() as session:
        stmt = select(UserAccount).where(UserAccount.factory_id == factory_id, UserAccount.role != "SUPER")
        if actor.role == "FACTORY_ADMIN":
            stmt = stmt.where((UserAccount.role == "OPERATOR") | (UserAccount.id == actor.id))
        return session.scalars(stmt.order_by(UserAccount.username_key)).all()


def management_super_set(database, username, password):
    _valid_input(username, username, password)
    try:
        with database.transaction() as session:
            row = session.scalar(select(UserAccount).where(UserAccount.role == "SUPER").with_for_update())
            if row is None:
                row = UserAccount(id=uuid.uuid4(), username=username, username_key=username.lower(), display_name=username,
                    role="SUPER", password_hash=rules.hash_password(password))
                session.add(row)
                session.flush()
                action = "user_created"
            else:
                row.username, row.username_key = username, username.lower()
                row.password_hash = rules.hash_password(password)
                row.failed_attempts, row.locked_until = 0, None
                row.active = True
                row.updated_at = row.password_changed_at = _now()
                row.version_number += 1
                _end_sessions(session, row.id, "password_reset")
                action = "password_reset"
            record_audit(session, action, username="management-command", target=row)
    except IntegrityError:
        raise AccountError("duplicate_username", 409) from None


def management_unlock(database, username):
    if not rules.valid_username(username):
        raise AccountError("invalid_account", 422)
    with database.transaction() as session:
        row = session.scalar(select(UserAccount).where(UserAccount.username_key == username.lower()).with_for_update())
        if row is None:
            raise AccountError("not_found", 404)
        row.failed_attempts, row.locked_until = 0, None
        row.version_number += 1
        row.updated_at = _now()
        record_audit(session, "user_updated", username="management-command", factory_id=row.factory_id,
               target=row, details={"fields": ["failed_attempts", "locked_until"]})
