"""Smart Track V2 INTERNAL FAKE DEMO - shared guard logic.

INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY.

Every Demo tool (setup, check, backend launcher, reset, seed) goes through this
module. It decides, and refuses when it cannot prove, that a connection is the
dedicated local Demo database:

- the connection URL is never read from the environment, from `.env` or from a
  command line: it is built here from fixed constants plus the local instance
  file and the password handed over on stdin;
- what the server reports about the live connection must match exactly
  (database name, role, role attributes, no role memberships, loopback server,
  database OID, database comment marker and the marker row);
- the application schema must be exactly the packaged Alembic head with exactly
  the known application tables.

Messages are fixed text; they never contain a password or a URL.
"""

from __future__ import annotations

import ipaddress
import json
import os
import re
import sys
import uuid
from dataclasses import dataclass
from pathlib import Path
from typing import NoReturn

DEMO_DIR = Path(__file__).resolve().parent
PACKAGE_ROOT = DEMO_DIR.parent
BACKEND_DIR = PACKAGE_ROOT / "backend"

# --- fixed Demo identity ----------------------------------------------------

DEMO_DATABASE = "smarttrack_fakedemo"
DEMO_ROLE = "smarttrack_fakedemo_user"
DEMO_DB_HOST = "127.0.0.1"
MARKER = "SMARTTRACK_V2_INTERNAL_FAKE_DEMO"
META_SCHEMA = "stv2_demo_meta"
META_TABLE = "demo_identity"
DEFAULT_DB_PORT = 5432
DEFAULT_BACKEND_PORT = 18080
EXPECTED_ALEMBIC_HEAD = "0008"
LABEL = "INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY"

# Names a Demo database or role must never have, whatever the constants say.
FORBIDDEN_DATABASES = frozenset(
    {"postgres", "template0", "template1", "smarttrack", "smarttrack_dev",
     "smarttrack_prod", "smarttrack_production", "smarttrack_integration_test"}
)
FORBIDDEN_ROLES = frozenset({"postgres", "smarttrack_test_user", "smarttrack_dev_user"})

# Every application table at Alembic head 0008 (same set as the backend test
# support module), children before parents. Reset empties exactly these.
APPLICATION_TABLES = (
    "custom_field_versions",
    "custom_fields",
    "batch_field_catalog",
    "history_setting_changes",
    "scan_history",
    "reject_requests",
    "scan_decisions",
    "global_barcodes",
    "event_receipts",
    "batch_products",
    "batches",
    "barcode_profile_versions",
    "products",
    "factories",
)


class DemoRefused(Exception):
    """A Demo safety check failed. The message is fixed, safe text."""


def state_dir() -> Path:
    """%LOCALAPPDATA%\\SmartTrackV2-FakeDemo: everything mutable, outside the package."""
    base = os.environ.get("LOCALAPPDATA")
    if not base or not Path(base).is_absolute():
        raise DemoRefused("LOCALAPPDATA is not set to an absolute path")
    return Path(base) / "SmartTrackV2-FakeDemo"


def instance_file() -> Path:
    return state_dir() / "instance.json"


@dataclass(frozen=True)
class DemoInstance:
    instance_id: str
    database_oid: int
    db_port: int
    backend_port: int

    @staticmethod
    def load(path: Path | None = None) -> "DemoInstance":
        path = path or instance_file()
        try:
            raw = json.loads(path.read_text(encoding="utf-8"))
        except FileNotFoundError:
            raise DemoRefused("the Demo has not been set up on this Windows account (run Setup-DEMO first)") from None
        except (OSError, ValueError):
            raise DemoRefused("the Demo instance file cannot be read") from None
        return DemoInstance.from_dict(raw)

    @staticmethod
    def from_dict(raw: object) -> "DemoInstance":
        if not isinstance(raw, dict):
            raise DemoRefused("the Demo instance file is malformed")
        if raw.get("marker") != MARKER:
            raise DemoRefused("the Demo instance file does not carry the Demo marker")
        if raw.get("database") != DEMO_DATABASE or raw.get("role") != DEMO_ROLE or raw.get("db_host") != DEMO_DB_HOST:
            raise DemoRefused("the Demo instance file names another database, role or host")
        try:
            instance_id = str(uuid.UUID(str(raw.get("instance_id"))))
        except ValueError:
            raise DemoRefused("the Demo instance file has no valid instance ID") from None
        oid, db_port, backend_port = raw.get("database_oid"), raw.get("db_port"), raw.get("backend_port")
        for value in (oid, db_port, backend_port):
            if isinstance(value, bool) or not isinstance(value, int):
                raise DemoRefused("the Demo instance file is malformed")
        if oid <= 0 or not 1 <= db_port <= 65535 or not 1024 <= backend_port <= 65535:
            raise DemoRefused("the Demo instance file is malformed")
        if backend_port == db_port:
            raise DemoRefused("the Demo instance file is malformed")
        return DemoInstance(instance_id, oid, db_port, backend_port)

    def to_dict(self) -> dict[str, object]:
        return {
            "marker": MARKER,
            "label": LABEL,
            "instance_id": self.instance_id,
            "database": DEMO_DATABASE,
            "role": DEMO_ROLE,
            "db_host": DEMO_DB_HOST,
            "db_port": self.db_port,
            "database_oid": self.database_oid,
            "backend_port": self.backend_port,
        }


def database_comment(instance_id: str) -> str:
    return f"{MARKER}:{instance_id}"


def parse_database_comment(comment: str | None) -> str | None:
    """The instance ID in a Demo database comment, or None if it is not one."""
    if not comment or not comment.startswith(MARKER + ":"):
        return None
    try:
        return str(uuid.UUID(comment[len(MARKER) + 1:]))
    except ValueError:
        return None


_PASSWORD = re.compile(r"[A-Za-z0-9_\-]{24,128}")


def check_password_shape(password: str) -> str:
    """The Demo password is generated by Setup: URL-safe, 24 to 128 characters."""
    if not isinstance(password, str) or not _PASSWORD.fullmatch(password):
        raise DemoRefused("the Demo database password is missing or malformed (run Setup-DEMO again)")
    return password


def demo_url(instance: DemoInstance, password: str) -> str:
    """The only database URL the Demo ever uses. Built here, never read from outside."""
    check_password_shape(password)
    if DEMO_DATABASE in FORBIDDEN_DATABASES or DEMO_ROLE in FORBIDDEN_ROLES:
        raise DemoRefused("the Demo identity constants are not allowed")  # defensive
    return f"postgresql://{DEMO_ROLE}:{password}@{DEMO_DB_HOST}:{instance.db_port}/{DEMO_DATABASE}"


def read_password_from_stdin() -> str:
    """One line on stdin. The password is never accepted on the command line or in the environment."""
    line = sys.stdin.readline()
    return check_password_shape(line.strip())


def scrub_environment() -> None:
    """Removes backend and test database settings this process may have inherited.

    The Demo never takes its configuration from the environment; removing them
    also keeps the backend's unknown-variable check from tripping.
    """
    for name in list(os.environ):
        upper = name.upper()
        if (upper.startswith("SMARTTRACK_") and not upper.startswith("SMARTTRACK__")) or upper.startswith("STV2_"):
            del os.environ[name]
        elif upper in {"PGPASSWORD", "PGPASSFILE", "PGSERVICE", "PGSERVICEFILE", "PGHOST", "PGPORT",
                       "PGDATABASE", "PGUSER", "PGOPTIONS", "PGSSLMODE", "PGHOSTADDR"}:
            del os.environ[name]


def prepare_backend_import_path() -> None:
    if str(BACKEND_DIR) not in sys.path:
        sys.path.insert(0, str(BACKEND_DIR))


def demo_settings(instance: DemoInstance, password: str):
    """Backend Settings for the Demo: explicit values only, no `.env`, Fake-only."""
    prepare_backend_import_path()
    from app.config import Settings  # noqa: PLC0415

    settings = Settings(
        _env_file=None,
        environment="development",
        log_level="INFO",
        host="127.0.0.1",
        port=instance.backend_port,
        database_url=demo_url(instance, password),
        internal_fake_scan_enabled=True,
        scanner_mode="fake",
        feature_print_enabled=False,
        feature_report_enabled=False,
        feature_ai_enabled=False,
    )
    check_fake_only_settings(settings)
    return settings


def check_fake_only_settings(settings) -> None:
    """The Demo backend is Fake-only, loopback-only, never production."""
    if settings.environment != "development" or settings.is_production:
        raise DemoRefused("the Demo backend must run with environment=development")
    if settings.scanner_mode != "fake":
        raise DemoRefused("the Demo backend must use the fake scanner mode")
    if not settings.internal_fake_scan_enabled:
        raise DemoRefused("the Demo backend needs the internal Fake scan endpoints")
    if settings.host != "127.0.0.1":
        raise DemoRefused("the Demo backend must bind 127.0.0.1 only")
    if settings.feature_print_enabled or settings.feature_report_enabled or settings.feature_ai_enabled:
        raise DemoRefused("the Demo backend must not enable unimplemented features")
    if settings.database_url is None:
        raise DemoRefused("the Demo backend has no database")
    from sqlalchemy.engine import make_url  # noqa: PLC0415

    url = make_url(settings.database_url.get_secret_value())
    if url.host != DEMO_DB_HOST or url.database != DEMO_DATABASE or url.username != DEMO_ROLE:
        raise DemoRefused("the Demo backend is configured for another database")


# --- checks against the live connection -------------------------------------


def _is_loopback(address: object) -> bool:
    if address is None:
        return False
    try:
        ip = ipaddress.ip_interface(str(address)).ip
    except ValueError:
        return False
    if isinstance(ip, ipaddress.IPv6Address) and ip.ipv4_mapped is not None:
        ip = ip.ipv4_mapped
    return ip.is_loopback


def verify_connected_role(connection) -> None:
    """Database name, role and role attributes, as the server reports them."""
    from sqlalchemy import text  # noqa: PLC0415

    row = connection.execute(text(
        "SELECT current_database(), current_user, session_user, inet_server_addr(),"
        " r.rolsuper, r.rolcreatedb, r.rolcreaterole, r.rolreplication, r.rolbypassrls,"
        " (SELECT count(*) FROM pg_auth_members m WHERE m.member = r.oid)"
        " FROM pg_roles r WHERE r.rolname = current_user"
    )).one()
    name, current, session, server_addr, superuser, createdb, createrole, replication, bypassrls, memberships = row
    if name != DEMO_DATABASE:
        raise DemoRefused("connected to a database that is not the Demo database")
    if current != DEMO_ROLE or session != DEMO_ROLE:
        raise DemoRefused("connected with a role that is not the Demo role")
    if superuser or createdb or createrole or replication or bypassrls:
        raise DemoRefused("the Demo role has administrator attributes; it must be a plain login role")
    if memberships:
        raise DemoRefused("the Demo role is a member of other roles; it must have none")
    if not _is_loopback(server_addr):
        raise DemoRefused("the Demo database server is not on the loopback interface")


def verify_identity(connection, instance: DemoInstance) -> None:
    """The exact Demo database created by Setup for this Windows account."""
    from sqlalchemy import text  # noqa: PLC0415

    verify_connected_role(connection)
    oid, owner, comment = connection.execute(text(
        "SELECT d.oid::bigint, pg_get_userbyid(d.datdba), shobj_description(d.oid, 'pg_database')"
        " FROM pg_database d WHERE d.datname = current_database()"
    )).one()
    if int(oid) != instance.database_oid:
        raise DemoRefused("the Demo database is not the one Setup created (database OID differs)")
    if owner != DEMO_ROLE:
        raise DemoRefused("the Demo database is not owned by the Demo role")
    if parse_database_comment(comment) != instance.instance_id:
        raise DemoRefused("the Demo database marker does not match this Demo instance")
    exists = connection.execute(text(
        "SELECT to_regclass(:name) IS NOT NULL"), {"name": f"{META_SCHEMA}.{META_TABLE}"}).scalar_one()
    if not exists:
        raise DemoRefused("the Demo marker table is missing")
    rows = connection.execute(text(
        f"SELECT marker, instance_id::text FROM {META_SCHEMA}.{META_TABLE}")).all()
    if len(rows) != 1 or rows[0][0] != MARKER or rows[0][1] != instance.instance_id:
        raise DemoRefused("the Demo marker row does not match this Demo instance")


def public_tables(connection) -> set[str]:
    from sqlalchemy import text  # noqa: PLC0415

    return set(connection.execute(text(
        "SELECT tablename FROM pg_tables WHERE schemaname = 'public'")).scalars())


def packaged_alembic_head() -> str:
    """The head revision of the migrations shipped in this package."""
    from alembic.config import Config  # noqa: PLC0415
    from alembic.script import ScriptDirectory  # noqa: PLC0415

    config = Config(str(BACKEND_DIR / "alembic.ini"))
    heads = ScriptDirectory.from_config(config).get_heads()
    if heads != [EXPECTED_ALEMBIC_HEAD]:
        raise DemoRefused("the packaged migrations do not end at the expected revision")
    return heads[0]


def verify_schema_ready(connection) -> None:
    """Exactly the packaged head, exactly the application tables, all owned by the Demo role."""
    from sqlalchemy import text  # noqa: PLC0415

    tables = public_tables(connection)
    expected = set(APPLICATION_TABLES) | {"alembic_version"}
    if tables != expected:
        missing = sorted(expected - tables)
        unknown = sorted(tables - expected)
        detail = []
        if missing:
            detail.append(f"missing: {', '.join(missing)}")
        if unknown:
            detail.append(f"unexpected: {', '.join(unknown)}")
        raise DemoRefused("the Demo database schema is not ready (" + "; ".join(detail) + ")")
    versions = connection.execute(text("SELECT version_num FROM alembic_version")).scalars().all()
    if versions != [packaged_alembic_head()]:
        raise DemoRefused("the Demo database is not at the packaged migration head (run Setup-DEMO)")
    owners = set(connection.execute(text(
        "SELECT DISTINCT tableowner FROM pg_tables WHERE schemaname = 'public'")).scalars())
    if owners != {DEMO_ROLE}:
        raise DemoRefused("some Demo tables are not owned by the Demo role")


def open_verified_database(instance: DemoInstance, password: str, *, require_schema: bool):
    """A backend Database whose live connection passed every identity check."""
    prepare_backend_import_path()
    from sqlalchemy.exc import OperationalError  # noqa: PLC0415

    from app.infrastructure.database import Database, DatabaseUnavailableError  # noqa: PLC0415

    database = Database(demo_url(instance, password))
    try:
        with database.engine.connect() as connection:
            verify_identity(connection, instance)
            if require_schema:
                verify_schema_ready(connection)
    except (DatabaseUnavailableError, OperationalError):
        database.dispose()
        raise DemoRefused(
            "the Demo database cannot be reached, or refused the Demo login (is PostgreSQL running?"
            " was Setup-DEMO completed?)") from None
    except DemoRefused:
        database.dispose()
        raise
    except Exception as exc:  # noqa: BLE001 - driver text may name host/user; never print it
        database.dispose()
        raise DemoRefused(f"the Demo database could not be checked ({type(exc).__name__})") from None
    return database


def fail(message: str, code: int = 3) -> NoReturn:
    print(f"REFUSED {message}", flush=True)
    raise SystemExit(code)
