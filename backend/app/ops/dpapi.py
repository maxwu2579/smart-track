"""Windows DPAPI, current-user scope: only this Windows account on this computer can decrypt.

Used for the database password and the station credential of a same-machine
installation. Each kind of secret has its own fixed entropy, so a blob of one kind
cannot be read as another. No secret is ever passed on a command line, in the
environment or written in plain text.
"""

import ctypes
import os
import sys
from ctypes import wintypes
from pathlib import Path

DATABASE_PASSWORD_ENTROPY = b"SmartTrackV2.DatabasePassword.v1"
# The client reads this blob with the same entropy (SmartTrack.ClientCore StationCredentialStore).
STATION_CREDENTIAL_ENTROPY = b"SmartTrackV2.StationCredential.v1"
# Installer secrets of the product-managed PostgreSQL (machine scope, ACL-limited files).
MANAGED_ADMIN_ENTROPY = b"SmartTrackV2.ManagedPostgresAdmin.v1"
MANAGED_BOOTSTRAP_ENTROPY = b"SmartTrackV2.ManagedBootstrap.v1"

_CRYPTPROTECT_UI_FORBIDDEN = 0x1
# Machine scope: any account on this computer can decrypt; used only for files whose access is limited by ACL
# (the installer's secrets, written by an elevated process for a user that is not known yet).
_CRYPTPROTECT_LOCAL_MACHINE = 0x4


class DpapiError(Exception):
    """A DPAPI call failed. Fixed text."""


class _Blob(ctypes.Structure):
    _fields_ = [("cbData", wintypes.DWORD), ("pbData", ctypes.POINTER(ctypes.c_char))]


def _blob(data: bytes) -> tuple[_Blob, ctypes.Array]:  # type: ignore[type-arg]
    buffer = ctypes.create_string_buffer(data, len(data))
    return _Blob(len(data), ctypes.cast(buffer, ctypes.POINTER(ctypes.c_char))), buffer


def _call(protect: bool, data: bytes, entropy: bytes, machine: bool = False) -> bytes:
    if sys.platform != "win32":
        raise DpapiError("DPAPI is available on Windows only.")
    crypt32 = ctypes.windll.crypt32  # type: ignore[attr-defined]
    kernel32 = ctypes.windll.kernel32  # type: ignore[attr-defined]
    data_in, _keep_data = _blob(data)
    entropy_in, _keep_entropy = _blob(entropy)
    out = _Blob()
    function = crypt32.CryptProtectData if protect else crypt32.CryptUnprotectData
    ok = function(
        ctypes.byref(data_in), None, ctypes.byref(entropy_in), None, None,
        _CRYPTPROTECT_UI_FORBIDDEN | (_CRYPTPROTECT_LOCAL_MACHINE if machine and protect else 0), ctypes.byref(out),
    )
    if not ok:
        raise DpapiError("The secret could not be " + ("protected." if protect else "read (another Windows account, or damaged)."))
    try:
        return ctypes.string_at(out.pbData, out.cbData)
    finally:
        kernel32.LocalFree(out.pbData)


def protect(data: bytes, entropy: bytes, machine: bool = False) -> bytes:
    return _call(True, data, entropy, machine)


def unprotect(blob: bytes, entropy: bytes) -> bytes:
    return _call(False, blob, entropy)


def write_protected(path: Path, secret: str, entropy: bytes, machine: bool = False) -> None:
    """Writes the DPAPI blob atomically: the old file is replaced only by a complete new one."""
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name(path.name + ".tmp")
    temporary.write_bytes(protect(secret.encode("utf-8"), entropy, machine))
    os.replace(temporary, path)


def read_protected(path: Path, entropy: bytes) -> str:
    try:
        blob = path.read_bytes()
    except OSError:
        raise DpapiError("The protected secret file is missing or cannot be read.") from None
    return unprotect(blob, entropy).decode("utf-8")
