"""Pure account validation, credential hashing and authorization rules."""
import base64
import hashlib
import hmac
import re
import secrets
from datetime import datetime, timedelta

ITERATIONS = 600_000
LOCK_ATTEMPTS = 5
LOCK_DURATION = timedelta(minutes=5)
_USERNAME = re.compile(r"[A-Za-z][A-Za-z0-9_.-]{0,63}\Z")


def valid_password(password: str) -> bool:
    return isinstance(password, str) and 8 <= len(password) <= 128 and not password.isspace()


def valid_username(username: str) -> bool:
    return isinstance(username, str) and _USERNAME.fullmatch(username) is not None


def hash_password(password: str) -> str:
    if not valid_password(password):
        raise ValueError("Password must be 8–128 characters and not all whitespace.")
    salt = secrets.token_bytes(16)
    digest = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, ITERATIONS)
    return "pbkdf2_sha256${}${}${}".format(ITERATIONS, base64.b64encode(salt).decode(), base64.b64encode(digest).decode())


def verify_password(password: str, stored: str) -> bool:
    try:
        algorithm, iterations, salt, digest = stored.split("$")
        count = int(iterations)
        if algorithm != "pbkdf2_sha256" or not 1 <= count <= 10_000_000:
            return False
        salt_bytes = base64.b64decode(salt, validate=True)
        expected = base64.b64decode(digest, validate=True)
        if len(salt_bytes) != 16 or len(expected) != 32:
            return False
        actual = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt_bytes, count)
        return hmac.compare_digest(actual, expected)
    except (ValueError, TypeError, UnicodeError, OverflowError):
        return False


def can_manage(actor, target, *, disabling: bool = False) -> bool:
    if target.role == "SUPER" or (disabling and actor.id == target.id):
        return False
    return actor.role == "SUPER" or (actor.role == "FACTORY_ADMIN" and target.role == "OPERATOR"
                                      and actor.factory_id == target.factory_id)


def can_export(user) -> bool:
    return user.role in ("SUPER", "FACTORY_ADMIN") or (user.role == "OPERATOR" and user.can_export_history)


def lock_after_failure(attempts: int, now: datetime) -> tuple[int, datetime | None]:
    attempts += 1
    return attempts, now + LOCK_DURATION if attempts >= LOCK_ATTEMPTS else None
