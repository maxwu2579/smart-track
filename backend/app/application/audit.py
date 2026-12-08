"""Append-only reporting and factory-scoped audit history."""
import base64
import json
import re
import unicodedata
import uuid
from datetime import UTC, datetime
from collections.abc import Callable
from typing import Any

from sqlalchemy import and_, or_, select

from app.infrastructure.database import Database
from app.infrastructure.models import AuditEvent, Factory, UserAccount


class AuditError(Exception):
    """A refused audit report or query; the API answers with `status` and `code`."""

    def __init__(self, code: str, status: int = 400):
        self.code, self.status = code, status
        super().__init__({"not_found": "Not found.", "invalid_audit_event": "Invalid audit event."}
                         .get(code, "Audit operation refused."))


def record_audit(session, action, *, station=None, factory_id=None, details=None):
    """Add one audit row in the caller's transaction. This edition has no user accounts: no actor is recorded."""
    session.add(AuditEvent(id=uuid.uuid4(), action=action, factory_id=factory_id,
        station_id=station.station_id if station else None, actor_user_id=None, actor_username=None,
        details=details or {}))

_KEY = re.compile(r"^[a-z][a-z0-9_]{0,31}$")
_TOKEN_LIKE = re.compile(r"(?<![A-Za-z0-9_-])(?:stv2s_)?[A-Za-z0-9_-]{43}(?![A-Za-z0-9_-])")
# The comma-separated names of the settings that changed, never their values.
_FIELD_NAMES = re.compile(r"[A-Za-z][A-Za-z0-9_.]{0,63}(?:,[A-Za-z][A-Za-z0-9_.]{0,63})*")
_SETTING_AREAS = frozenset({"camera", "plc", "plc_engineering", "image_preview", "machine"})
# A PLC address the client may write (client MachineAddress.Text): D100, D100.3, M12, X10, Y5. SM and SD are read only.
_MACHINE_ADDRESS = re.compile(r"^(?:D(?:0|[1-9][0-9]{0,4})(?:\.[0-9A-F])?|M(?:0|[1-9][0-9]{0,4})|[XY](?:0|[1-7][0-7]{0,3}))$")
# 0.11.14's fixed operations of the FUKA page (still accepted; 0.11.15 reports machine_write instead).
_MACHINE_COMMANDS = frozenset(
    ["alarm_reset", "buzzer_reset", "dispense", "ng_stop_machine", "ng_reject_product"]
    + [f"{name}_{state}" for name in ("label", "reject", "reject_forced", "btjd", "btjd_forced") for state in ("on", "off")]
    + [f"reset_{name}_counter" for name in ("product", "label", "total_product", "total_label", "system_product", "system_label")])


def _code(value: object) -> bool:
    """A Product or Batch code as the client shows it: short, visible text."""
    return (isinstance(value, str) and 1 <= len(value) <= 64 and value.strip() == value
            and unicodedata.normalize("NFC", value) == value
            and not any(unicodedata.category(c) in ("Cc", "Cf", "Cs", "Zl", "Zp") for c in value))


def _session_number(value: object) -> bool:
    return type(value) is int and 0 <= value <= 2_147_483_647


# Each action accepts only these detail keys, each with a fixed value shape. Free text is never
# accepted: an unexpected value could be a password typed into the wrong box.
_SCHEMAS: dict[str, dict[str, Callable[[object], bool]]] = {
    "production_started": {"product_code": _code, "batch_code": _code, "session": _session_number},
    "production_stopped": {"product_code": _code, "batch_code": _code, "session": _session_number},
    "product_switched": {
        "from_product_code": _code, "to_product_code": _code, "batch_code": _code,
        "unlocked": lambda value: type(value) is bool,
    },
    "machine_command": {
        "command": lambda value: value in _MACHINE_COMMANDS,
        "result": lambda value: value in ("done", "failed"),
        "simulated": lambda value: type(value) is bool,
    },
    "machine_write": {
        "address": lambda value: isinstance(value, str) and _MACHINE_ADDRESS.fullmatch(value) is not None,
        "operation": lambda value: value in (
            "press", "on", "off", "set", "reset", "recipe", "test_write", "test_press", "hold", "release", "lock",
        ),
        "value": lambda value: type(value) is int and -(2**31) <= value < 2**31,
        "result": lambda value: value in ("done", "failed"),
        "simulated": lambda value: type(value) is bool,
    },
    "settings_changed": {
        "area": lambda value: value in _SETTING_AREAS,
        "fields": lambda value: isinstance(value, str) and len(value) <= 300 and _FIELD_NAMES.fullmatch(value) is not None,
    },
}
_REQUIRED = {
    "settings_changed": frozenset({"area"}),
    "machine_command": frozenset({"command", "result", "simulated"}),
    "machine_write": frozenset({"address", "operation", "result", "simulated"}),
    "product_switched": frozenset({"from_product_code", "to_product_code"}),
}


def validate_report(action: str, details: dict[str, Any], secrets: tuple[str, ...]) -> None:
    """Refuse unknown actions and any detail outside the action's fixed schema."""
    schema = _SCHEMAS.get(action) if isinstance(action, str) else None
    if schema is None or not _REQUIRED.get(action, frozenset()) <= set(details):
        raise AuditError("invalid_audit_event", 422)
    for key, value in details.items():
        check = schema.get(key) if isinstance(key, str) and _KEY.fullmatch(key) else None
        if check is None or not check(value):
            raise AuditError("invalid_audit_event", 422)
        # Defence in depth: a credential that slipped into a code is still refused.
        if isinstance(value, str) and (_TOKEN_LIKE.search(value) or any(secret and secret in value for secret in secrets)):
            raise AuditError("invalid_audit_event", 422)


def report(database: Database, factory_id: uuid.UUID, action: str, details: dict[str, Any],
           station: Any = None) -> None:
    """Insert one report after checking the factory and station scope."""
    if station is not None and factory_id != station.factory_id:
        raise AuditError("not_found", 404)
    with database.transaction() as session:
        if session.get(Factory, factory_id) is None:
            raise AuditError("not_found", 404)
        session.add(AuditEvent(id=uuid.uuid4(), factory_id=factory_id,
            station_id=station.station_id if station else None,
            actor_user_id=None, actor_username=None,
            action=action, details=details))


def _cursor(moment: datetime, identifier: uuid.UUID) -> str:
    data = json.dumps([moment.astimezone(UTC).isoformat(), str(identifier)], separators=(",", ":"))
    return base64.urlsafe_b64encode(data.encode("ascii")).decode("ascii").rstrip("=")


def _parse_cursor(value: str) -> tuple[datetime, uuid.UUID]:
    try:
        if len(value) > 256 or not re.fullmatch(r"[A-Za-z0-9_-]+", value):
            raise ValueError()
        decoded = base64.b64decode(value + "=" * (-len(value) % 4), altchars=b"-_", validate=True)
        data = json.loads(decoded.decode("ascii"))
        if not isinstance(data, list) or len(data) != 2 or not all(isinstance(x, str) for x in data):
            raise ValueError()
        moment, identifier = datetime.fromisoformat(data[0]), uuid.UUID(data[1])
        if moment.tzinfo is None or _cursor(moment, identifier) != value:
            raise ValueError()
        return moment, identifier
    except (ValueError, TypeError, UnicodeError, OverflowError):
        raise AuditError("invalid_audit_event", 422) from None


def list_events(database: Database, factory_id: uuid.UUID, *,
                occurred_from: datetime | None, occurred_to: datetime | None, action: str | None,
                limit: int, before: str | None) -> dict[str, Any]:
    """Return a stable descending keyset page, restricted to one factory."""
    if any(value is not None and (value.tzinfo is None or value.utcoffset() is None)
           for value in (occurred_from, occurred_to)):
        raise AuditError("invalid_audit_event", 422)
    if occurred_from is not None and occurred_to is not None and occurred_from >= occurred_to:
        raise AuditError("invalid_audit_event", 422)
    cursor = _parse_cursor(before) if before is not None else None
    with database.session() as session:
        if session.get(Factory, factory_id) is None:
            raise AuditError("not_found", 404)
        query = (select(AuditEvent, UserAccount.username)
                 .outerjoin(UserAccount, and_(AuditEvent.target_type == "user", AuditEvent.target_id == UserAccount.id))
                 .where(AuditEvent.factory_id == factory_id))
        if occurred_from is not None:
            query = query.where(AuditEvent.occurred_at >= occurred_from)
        if occurred_to is not None:
            query = query.where(AuditEvent.occurred_at < occurred_to)
        if action is not None:
            query = query.where(AuditEvent.action == action)
        if cursor is not None:
            moment, identifier = cursor
            query = query.where(or_(AuditEvent.occurred_at < moment,
                and_(AuditEvent.occurred_at == moment, AuditEvent.id < identifier)))
        rows = session.execute(query.order_by(AuditEvent.occurred_at.desc(), AuditEvent.id.desc()).limit(limit + 1)).all()
        page = rows[:limit]
        items = [{"id": event.id, "occurred_at": event.occurred_at, "action": event.action,
                  "actor_username": event.actor_username, "target_type": event.target_type,
                  "target_id": event.target_id, "target_username": username, "details": event.details}
                 for event, username in page]
        next_cursor = _cursor(page[-1][0].occurred_at, page[-1][0].id) if len(rows) > limit else None
        return {"items": items, "next": next_cursor}
