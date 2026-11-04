"""Machine identifiers and signed, offline license codes."""
import base64
import binascii
import hashlib
import struct
from dataclasses import dataclass
from collections.abc import Iterable
from datetime import UTC, date, datetime, time, timedelta

from cryptography.exceptions import InvalidSignature
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PublicKey

MACHINE_DOMAIN = b"SmartTrackV2.Machine.v1\n"
LICENSE_DOMAIN = b"SmartTrackV2.License.v1\n"
EPOCH = date(2026, 1, 1)
DURATIONS = frozenset({3, 7, 30, 365})


class InvalidLicenseKey(ValueError):
    """An invalid license code, without its contents in the error."""
    def __init__(self) -> None:
        super().__init__("Invalid license key.")


@dataclass(frozen=True)
class LicenseKey:
    """Parsed fields and exact signed bytes, without storing a private key."""
    key_id: bytes
    machine: bytes
    issued_day: int
    duration_days: int
    payload: bytes
    signature: bytes

    @property
    def issued_date(self) -> date:
        return EPOCH + timedelta(days=self.issued_day)


def machine_hash(machine_guid: str) -> bytes:
    """Derive an eight-byte machine identifier from a Windows MachineGuid."""
    return hashlib.sha256(MACHINE_DOMAIN + machine_guid.lower().encode("utf-8")).digest()[:8]


def format_machine_id(machine: bytes) -> str:
    if not isinstance(machine, bytes) or len(machine) != 8:
        raise ValueError("Invalid machine identifier.")
    value = machine.hex().upper()
    return "-".join(value[i:i + 4] for i in range(0, 16, 4))


def format_key(payload: bytes, signature: bytes) -> str:
    if len(payload) != 21 or len(signature) != 64:
        raise InvalidLicenseKey()
    encoded = base64.b32encode(payload + signature).decode("ascii").rstrip("=")
    return "STV2-" + "-".join(encoded[i:i + 5] for i in range(0, len(encoded), 5))


def parse_key(value: str) -> LicenseKey:
    """Parse a bounded code; whitespace and separators are ignored."""
    if not isinstance(value, str) or len(value) > 400:
        raise InvalidLicenseKey()
    compact = "".join(c for c in value.upper() if c != "-" and not c.isspace())
    if not compact.startswith("STV2") or len(compact) != 140:
        raise InvalidLicenseKey()
    try:
        encoded = compact[4:]
        decoded = base64.b32decode(encoded, casefold=False)
        if len(decoded) != 85 or base64.b32encode(decoded).decode("ascii") != encoded:
            raise InvalidLicenseKey()
        payload, signature = decoded[:21], decoded[21:]
        version, key_id, machine, issued, duration = struct.unpack(">B8s8sHH", payload)
        if version != 1 or duration not in DURATIONS:
            raise InvalidLicenseKey()
        return LicenseKey(key_id, machine, issued, duration, payload, signature)
    except (ValueError, TypeError, binascii.Error, struct.error):
        raise InvalidLicenseKey() from None


def verify_key(key: LicenseKey, public_key: bytes) -> bool:
    """Verify the signature, including the domain separator."""
    try:
        Ed25519PublicKey.from_public_bytes(public_key).verify(key.signature, LICENSE_DOMAIN + key.payload)
        return True
    except (ValueError, TypeError, InvalidSignature):
        return False


def authenticated_keys(rows: Iterable[object], public_key: bytes, machine: bytes) -> tuple[list[LicenseKey], int]:
    """Reconstruct and verify each row; count invalid rows without exposing their contents."""
    valid: list[LicenseKey] = []
    invalid = 0
    for row in rows:
        try:
            key_id = row.key_id
            row_machine = row.machine
            signature = row.signature
            issued_day = row.issued_day
            duration = row.duration_days
            if (not isinstance(key_id, bytes) or len(key_id) != 8
                    or not isinstance(row_machine, bytes) or len(row_machine) != 8
                    or not isinstance(signature, bytes) or len(signature) != 64
                    or type(issued_day) is not int or not 0 <= issued_day <= 65535
                    or type(duration) is not int or duration not in DURATIONS):
                invalid += 1
                continue
            payload = struct.pack(">B8s8sHH", 1, key_id, row_machine, issued_day, duration)
            key = LicenseKey(key_id, row_machine, issued_day, duration, payload, signature)
            if row_machine != machine or not verify_key(key, public_key):
                invalid += 1
                continue
            valid.append(key)
        except (AttributeError, TypeError, ValueError, struct.error):
            invalid += 1
    return valid, invalid


def effective_expiry(rows: Iterable[object], public_key: bytes, machine: bytes) -> tuple[datetime | None, int | None]:
    """Calculate expiry and the newest issue day solely from verified unique keys."""
    valid, _ = authenticated_keys(rows, public_key, machine)
    unique: dict[bytes, LicenseKey] = {}
    for key in sorted(valid, key=lambda item: (item.issued_day, item.key_id)):
        unique.setdefault(key.key_id, key)
    expires: datetime | None = None
    newest: int | None = None
    for key in unique.values():
        # The issue day counts in full: a 3-day key issued at any time on day D runs to the end of D + 3 (UTC).
        issued = datetime.combine(key.issued_date + timedelta(days=1), time.min, tzinfo=UTC)
        expires = max(expires, issued) + timedelta(days=key.duration_days) if expires is not None else issued + timedelta(days=key.duration_days)
        newest = key.issued_day
    return expires, newest
