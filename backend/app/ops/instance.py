"""A same-machine installation: its fixed identity, files and verified database connection.

One installation = one instance folder (per Windows account) + one PostgreSQL database
on 127.0.0.1 + one plain login role. Two kinds exist, each with its own fixed names
and folder, so a Fake acceptance run can never touch the production database:

- `production`: database `smarttrack_v2`, role `smarttrack_v2_app`. The backend
  refuses synthetic scans.
- `acceptance`: database `smarttrack_v2_acceptance`, role `smarttrack_v2_acceptance_app`.
  The backend accepts synthetic scans (Fake devices) for acceptance only.

An optional instance name (lowercase letters and digits) gives a further, fully separate
installation of the same kind: `_<name>` is appended to the database and role names, so
a second acceptance (or a test production) installation never touches an existing one.

Instance folder:

    instance.json            identity, ports; no secret
    secrets/database.dpapi   the role's password, DPAPI current user
    client-state/            the client's state folder; station.credential (DPAPI)
    run/                     backend status file, stop file
    logs/                    backend log, rotated by size

Every command verifies, on the live connection, the database name, role, role
attributes, loopback server, database OID and the comment marker written by setup.
Messages are fixed text; they never contain a password, URL or credential.
"""

import json
import os
import re
import uuid
from dataclasses import dataclass
from pathlib import Path
from typing import Literal

from app.ops import dpapi

MARKER = "SMARTTRACK_V2_SAME_MACHINE"
DB_HOST = "127.0.0.1"
KINDS: dict[str, tuple[str, str]] = {
    "production": ("smarttrack_v2", "smarttrack_v2_app"),
    "acceptance": ("smarttrack_v2_acceptance", "smarttrack_v2_acceptance_app"),
}
_INSTALLATION_ID = re.compile(r"stv2-[0-9a-f]{32}")
_INSTANCE_NAME = re.compile(r"[a-z0-9]{1,16}")
_PASSWORD = re.compile(r"[A-Za-z0-9_\-]{32,128}")

Kind = Literal["production", "acceptance"]


class InstanceRefused(Exception):
    """A safety check failed. The message is fixed, safe text."""


def scrub_environment() -> None:
    """Configuration never comes from the environment: drop backend, test and libpq variables."""
    for name in list(os.environ):
        upper = name.upper()
        if (upper.startswith("SMARTTRACK_") and not upper.startswith("SMARTTRACK__")) or upper.startswith("STV2_"):
            del os.environ[name]
        elif upper.startswith("PG"):
            del os.environ[name]


def check_name(name: str | None) -> str | None:
    if name is not None and not _INSTANCE_NAME.fullmatch(name):
        raise InstanceRefused("the instance name must be 1 to 16 lowercase letters or digits")
    return name


def names(kind: str, name: str | None) -> tuple[str, str]:
    """(database, role) of an installation of this kind and optional name."""
    database, role = KINDS[kind]
    if name is None:
        return database, role
    return f"{database}_{check_name(name)}", f"{role.removesuffix('_app')}_{name}_app"


def database_comment(kind: str, installation_id: str) -> str:
    return f"{MARKER}:{kind}:{installation_id}"


@dataclass(frozen=True)
class Instance:
    root: Path
    kind: Kind
    installation_id: str
    db_port: int
    database_oid: int
    backend_port: int
    name: str | None = None

    # --- files ------------------------------------------------------------------------

    @property
    def database(self) -> str:
        return names(self.kind, self.name)[0]

    @property
    def role(self) -> str:
        return names(self.kind, self.name)[1]

    @staticmethod
    def file(root: Path) -> Path:
        return root / "instance.json"

    @staticmethod
    def password_file(root: Path) -> Path:
        return root / "secrets" / "database.dpapi"

    @property
    def credential_file(self) -> Path:
        return self.root / "client-state" / "station.credential"

    @property
    def run_dir(self) -> Path:
        return self.root / "run"

    @property
    def log_dir(self) -> Path:
        return self.root / "logs"

    # --- load / save ------------------------------------------------------------------

    @staticmethod
    def check_root(root: str | None) -> Path:
        if not root:
            raise InstanceRefused("--instance-root is required for this command")
        path = Path(root)
        if not path.is_absolute():
            raise InstanceRefused("the instance folder must be an absolute path")
        return path.resolve()

    @staticmethod
    def load(root: Path) -> "Instance":
        try:
            raw = json.loads(Instance.file(root).read_text(encoding="utf-8"))
        except FileNotFoundError:
            raise InstanceRefused("this instance has not been set up (run the setup first)") from None
        except (OSError, ValueError):
            raise InstanceRefused("the instance file cannot be read") from None
        if not isinstance(raw, dict) or raw.get("marker") != MARKER:
            raise InstanceRefused("the instance file does not carry the Smart Track marker")
        kind = raw.get("kind")
        if kind not in KINDS:
            raise InstanceRefused("the instance file names an unknown kind")
        name = raw.get("name")
        if name is not None and (not isinstance(name, str) or not _INSTANCE_NAME.fullmatch(name)):
            raise InstanceRefused("the instance file names an invalid instance name")
        if (raw.get("database"), raw.get("role"), raw.get("db_host")) != (*names(kind, name), DB_HOST):
            raise InstanceRefused("the instance file names another database, role or host")
        installation_id = raw.get("installation_id")
        if not isinstance(installation_id, str) or not _INSTALLATION_ID.fullmatch(installation_id):
            raise InstanceRefused("the instance file has no valid installation ID")
        numbers = [raw.get(name) for name in ("db_port", "database_oid", "backend_port")]
        if any(isinstance(n, bool) or not isinstance(n, int) for n in numbers):
            raise InstanceRefused("the instance file is malformed")
        db_port, oid, backend_port = numbers
        if not (1 <= db_port <= 65535 and oid > 0 and 1024 <= backend_port <= 65535 and db_port != backend_port):
            raise InstanceRefused("the instance file is malformed")
        return Instance(root, kind, installation_id, db_port, oid, backend_port, name)

    def save(self) -> None:
        path = Instance.file(self.root)
        path.parent.mkdir(parents=True, exist_ok=True)
        temporary = path.with_suffix(".tmp")
        temporary.write_text(json.dumps({
            "marker": MARKER,
            "kind": self.kind,
            "name": self.name,
            "installation_id": self.installation_id,
            "database": self.database,
            "role": self.role,
            "db_host": DB_HOST,
            "db_port": self.db_port,
            "database_oid": self.database_oid,
            "backend_port": self.backend_port,
        }, indent=2), encoding="utf-8")
        os.replace(temporary, path)

    # --- secrets and settings ---------------------------------------------------------

    def database_url(self) -> str:
        try:
            password = dpapi.read_protected(Instance.password_file(self.root), dpapi.DATABASE_PASSWORD_ENTROPY)
        except dpapi.DpapiError as exc:
            raise InstanceRefused(f"the database password of this instance cannot be read: {exc}") from None
        if not _PASSWORD.fullmatch(password):
            raise InstanceRefused("the stored database password is malformed (run the setup again)")
        return f"postgresql://{self.role}:{password}@{DB_HOST}:{self.db_port}/{self.database}"

    def settings(self, *, log_level: str = "INFO"):  # type: ignore[no-untyped-def]
        """Production backend settings, explicit values only (no `.env`, no environment)."""
        from app.config import Settings  # noqa: PLC0415

        return Settings(
            _env_file=None,
            environment="production",
            log_level=log_level,
            host="127.0.0.1",
            port=self.backend_port,
            installation_id=self.installation_id,
            database_url=self.database_url(),
            internal_fake_scan_enabled=False,
            synthetic_scans_allowed=self.kind == "acceptance",
        )

    # --- live connection checks -------------------------------------------------------

    def verify(self, connection) -> None:  # type: ignore[no-untyped-def]
        """The exact database setup created for this instance, as the server reports it."""
        from sqlalchemy import text  # noqa: PLC0415

        row = connection.execute(text(
            "SELECT current_database(), current_user, host(inet_server_addr()),"
            " r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication OR r.rolbypassrls,"
            " (SELECT count(*) FROM pg_auth_members m WHERE m.member = r.oid),"
            " d.oid::bigint, pg_get_userbyid(d.datdba), shobj_description(d.oid, 'pg_database')"
            " FROM pg_roles r, pg_database d WHERE r.rolname = current_user AND d.datname = current_database()"
        )).one()
        name, user, server, elevated, memberships, oid, owner, comment = row
        if name != self.database or user != self.role or owner != self.role:
            raise InstanceRefused("connected to a database or role that is not this instance's")
        if elevated or memberships:
            raise InstanceRefused("the instance role has administrator attributes or role memberships")
        if server not in {"127.0.0.1", "::1"}:
            raise InstanceRefused("the database server is not on the loopback interface")
        if int(oid) != self.database_oid or comment != database_comment(self.kind, self.installation_id):
            raise InstanceRefused("the database is not the one this instance's setup created")


def new_installation_id() -> str:
    return f"stv2-{uuid.uuid4().hex}"


def default_root(kind: str) -> Path:
    base = os.environ.get("LOCALAPPDATA")
    if not base or not Path(base).is_absolute():
        raise InstanceRefused("LOCALAPPDATA is not set to an absolute path")
    return Path(base) / ("SmartTrackV2" if kind == "production" else "SmartTrackV2-Acceptance") / "instance"
