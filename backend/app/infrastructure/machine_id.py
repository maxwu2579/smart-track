"""Read the Windows machine identifier without writing to the registry."""
from collections.abc import Callable

from app.domain.license import machine_hash


def _read_machine_guid() -> str | None:
    try:
        import winreg
        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\Microsoft\Cryptography", 0,
                            winreg.KEY_READ | winreg.KEY_WOW64_64KEY) as key:
            value, _ = winreg.QueryValueEx(key, "MachineGuid")
            return value if isinstance(value, str) and value.strip() else None
    except (ImportError, OSError):
        return None


def get_machine_id(reader: Callable[[], str | None] = _read_machine_guid) -> bytes | None:
    """Return the derived bytes, or None if the local identity cannot be read."""
    try:
        guid = reader()
        return machine_hash(guid) if isinstance(guid, str) and guid.strip() else None
    except (OSError, UnicodeError, ValueError):
        return None
