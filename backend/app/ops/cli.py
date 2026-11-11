"""Management commands of a same-machine installation (`python -m app.ops <command>`).

Run by the launcher scripts (deploy/same-machine) as the Windows account that owns
the instance; they are the management permission. Configuration comes from the
instance folder only: never from the environment, `.env` or a command line secret.

    setup            create the role, database, migrations, Factory and first station
                     (administrator login on stdin, used once, never stored)
    migrate          apply the packaged migrations (idempotent)
    serve            run the backend until the stop file appears (or the parent exits)
    factory-add      create a Factory
    station-add      create a station of a Factory and write its credential for the client
    station-rekey    issue a new credential (the old one stops working) and write it
    station-revoke   revoke the station's credential; --disable also disables the station
    station-list     list stations (never a credential)
    history-setting  turn History recording on or off
    account-add      create a Factory account (JSON on stdin)
    account-list     list accounts without credential material
    account-unlock   clear a user's login lock
    license-status   show the Machine ID and the license state
    license-clock-reset  accept the current system time after the clock was set far ahead
    plc-engineering  set or show the PLC engineering record (readiness confirmation, Reject time window)
    sap-import       set a Factory's picklist folders and turn the SAP -> DN import on (--off: turn it off)
    sap-import-status  show every Factory's SAP import settings, state and mapping count
    sap-export       set a Factory's automatic CSV export into an outgoing folder (--off: turn it off)
    sap-export-status  show every Factory's automatic export settings and state

Output is fixed text, one result per line; a refusal is `REFUSED <reason>` and exit
code 3. No password, URL or credential is ever printed or logged.
"""

import argparse
import io
import json
import secrets
import socket
import sys
import threading
import time
from collections.abc import Callable
from datetime import UTC, datetime
from pathlib import Path
from typing import NoReturn

from app.ops import dpapi
from app.ops.instance import (
    DB_HOST,
    KINDS,
    MARKER,
    Instance,
    InstanceRefused,
    check_name,
    database_comment,
    names,
    new_installation_id,
    scrub_environment,
)

BACKEND_DIR = Path(__file__).resolve().parents[2]
STOP_FILE = "backend.stop"
STATUS_FILE = "backend-status.json"
_STARTUP_SECONDS = 30
_GRACEFUL_SECONDS = 20
_LOG_MAX_BYTES = 5 * 1024 * 1024
_LOG_BACKUPS = 10


def _refuse(message: str) -> NoReturn:
    print(f"REFUSED {message}", flush=True)
    raise SystemExit(3)


# --- database helpers ------------------------------------------------------------------


def _alembic_config(settings):  # type: ignore[no-untyped-def]
    from alembic.config import Config  # noqa: PLC0415

    config = Config(str(BACKEND_DIR / "alembic.ini"))
    config.attributes["settings"] = settings
    return config


def _expected_head() -> str:
    from alembic.script import ScriptDirectory  # noqa: PLC0415

    heads = ScriptDirectory.from_config(_alembic_config(None)).get_heads()
    if len(heads) != 1:
        raise InstanceRefused("the packaged migrations do not have exactly one head")
    return heads[0]


def _open(instance: Instance, *, require_head: bool):  # type: ignore[no-untyped-def]
    """The application Database of the instance, after its identity (and schema) passed every check."""
    from sqlalchemy import text  # noqa: PLC0415
    from sqlalchemy.exc import SQLAlchemyError  # noqa: PLC0415

    from app.infrastructure.database import Database, DatabaseError  # noqa: PLC0415

    settings = instance.settings()
    database = Database(settings.database_url)
    try:
        with database.engine.connect() as connection:
            instance.verify(connection)
            if require_head:
                exists = connection.execute(text("SELECT to_regclass('public.alembic_version') IS NOT NULL")).scalar_one()
                versions = connection.execute(text("SELECT version_num FROM alembic_version")).scalars().all() if exists else []
                if versions != [_expected_head()]:
                    raise InstanceRefused("the database is not at the packaged migration head (run migrate)")
    except InstanceRefused:
        database.dispose()
        raise
    except (DatabaseError, SQLAlchemyError):
        database.dispose()
        raise InstanceRefused("the database cannot be reached or refused the instance login (is PostgreSQL running?)") from None
    return settings, database


def _migrate(instance: Instance, *, pg_bin: str | None = None) -> str:
    from alembic import command  # noqa: PLC0415
    from alembic.util import CommandError  # noqa: PLC0415

    settings, database = _open(instance, require_head=False)
    from app.ops.backup import create_backup, heads  # noqa: PLC0415

    try:
        with database.engine.connect() as connection:
            current = heads(connection)
        if current and current != [_expected_head()]:
            destination = instance.root / "backups" / ("before-migrate-" + datetime.now(UTC).strftime("%Y%m%dT%H%M%S%fZ"))
            create_backup(instance, database, destination, pg_bin=pg_bin)
            print(f"OK pre-migration database backup: {destination}", flush=True)
    finally:
        database.dispose()
    try:
        command.upgrade(_alembic_config(settings), "head")
    except CommandError as exc:  # fixed text by migrations/env.py
        raise InstanceRefused(f"migration failed: {exc}") from None
    _, database = _open(instance, require_head=True)
    database.dispose()
    return _expected_head()


def _credential_target(instance: Instance, argument: str | None) -> Path:
    """Where a station credential is stored: this instance's client by default, or another client's state folder."""
    if argument is None:
        return instance.credential_file
    path = Path(argument)
    if not path.is_absolute():
        raise InstanceRefused("the credential file must be an absolute path")
    return path


def _write_credential(instance: Instance, credential: str, target: Path | None = None) -> None:
    dpapi.write_protected(target or instance.credential_file, credential, dpapi.STATION_CREDENTIAL_ENTROPY)


# --- setup ----------------------------------------------------------------------------


def _admin_phase(
    kind: str, name: str | None, admin_user: str, admin_password: str, db_port: int, role_password: str
) -> tuple[str, int]:
    """Creates (or re-keys) the role and creates (or reuses) the database. Returns (installation ID, OID)."""
    import psycopg  # noqa: PLC0415
    from psycopg import sql  # noqa: PLC0415

    database_name, role = names(kind, name)
    role_marker = f"{MARKER}:{kind}"
    try:
        connection = psycopg.connect(
            host=DB_HOST, port=db_port, dbname="postgres", user=admin_user, password=admin_password,
            connect_timeout=5, autocommit=True, application_name="smart-track-setup")
    except psycopg.Error:
        raise InstanceRefused("could not log in to PostgreSQL on 127.0.0.1 as the administrator") from None
    with connection:
        if connection.execute("SELECT host(inet_server_addr())").fetchone()[0] not in {"127.0.0.1", "::1"}:
            raise InstanceRefused("the PostgreSQL server is not on the loopback interface")
        existing = connection.execute(
            "SELECT rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls,"
            " shobj_description(oid, 'pg_authid') FROM pg_roles WHERE rolname = %s", (role,)).fetchone()
        if existing is None:
            connection.execute(sql.SQL(
                "CREATE ROLE {} WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT"
                " NOREPLICATION NOBYPASSRLS CONNECTION LIMIT 20 PASSWORD {}").format(
                    sql.Identifier(role), sql.Literal(role_password)))
            connection.execute(sql.SQL("COMMENT ON ROLE {} IS {}").format(sql.Identifier(role), sql.Literal(role_marker)))
            print(f"created role {role}")
        else:
            elevated, comment = existing
            if comment != role_marker:
                raise InstanceRefused(f"a role named {role} exists but was not created by this setup; refusing")
            if elevated:
                raise InstanceRefused(f"the role {role} has administrator attributes; refusing")
            connection.execute(sql.SQL("ALTER ROLE {} WITH LOGIN PASSWORD {}").format(
                sql.Identifier(role), sql.Literal(role_password)))
            print(f"re-keyed existing role {role}")
        if connection.execute(
            "SELECT count(*) FROM pg_auth_members m JOIN pg_roles r ON r.oid = m.member WHERE r.rolname = %s",
            (role,)).fetchone()[0]:
            raise InstanceRefused(f"the role {role} is a member of other roles; refusing")

        found = connection.execute(
            "SELECT oid::bigint, pg_get_userbyid(datdba), shobj_description(oid, 'pg_database'),"
            " pg_encoding_to_char(encoding) FROM pg_database WHERE datname = %s", (database_name,)).fetchone()
        if found is None:
            installation_id = new_installation_id()
            connection.execute(sql.SQL("CREATE DATABASE {} WITH OWNER {} ENCODING 'UTF8' TEMPLATE template0").format(
                sql.Identifier(database_name), sql.Identifier(role)))
            connection.execute(sql.SQL("COMMENT ON DATABASE {} IS {}").format(
                sql.Identifier(database_name), sql.Literal(database_comment(kind, installation_id))))
            connection.execute(sql.SQL("REVOKE ALL ON DATABASE {} FROM PUBLIC").format(sql.Identifier(database_name)))
            connection.execute(sql.SQL("GRANT CONNECT, TEMPORARY ON DATABASE {} TO {}").format(
                sql.Identifier(database_name), sql.Identifier(role)))
            oid = connection.execute("SELECT oid::bigint FROM pg_database WHERE datname = %s", (database_name,)).fetchone()[0]
            print(f"created database {database_name}")
        else:
            oid, owner, comment, encoding = found
            prefix = f"{MARKER}:{kind}:"
            if not (comment or "").startswith(prefix):
                raise InstanceRefused(f"a database named {database_name} exists but was not created by this setup; refusing")
            if owner != role or encoding != "UTF8":
                raise InstanceRefused(f"the database {database_name} has another owner or encoding; refusing")
            installation_id = comment[len(prefix):]
            print(f"reusing existing database {database_name} (data kept)")
    return installation_id, int(oid)


def cmd_setup(args: argparse.Namespace) -> None:
    from app.application import product_configuration, stations  # noqa: PLC0415

    root = Instance.check_root(args.instance_root)
    if Instance.file(root).exists():
        _refuse("this instance is already set up; use migrate or the station commands")
    try:
        request = json.loads(sys.stdin.readline())
        admin_user, admin_password = request["admin_user"], request["admin_password"]
    except (ValueError, KeyError, TypeError):
        _refuse("the setup request on stdin is malformed")
    name = check_name(args.instance_name)
    if not isinstance(admin_user, str) or not admin_user.isidentifier() or admin_user.startswith("smarttrack_v2_"):
        _refuse("the administrator role name is not a plain identifier")

    role_password = secrets.token_urlsafe(32)
    # Stored first: if anything below fails, the password in force is still recoverable.
    dpapi.write_protected(Instance.password_file(root), role_password, dpapi.DATABASE_PASSWORD_ENTROPY)
    installation_id, oid = _admin_phase(args.kind, name, admin_user, admin_password, args.db_port, role_password)
    del admin_password, role_password
    instance = Instance(root, args.kind, installation_id, args.db_port, oid, args.backend_port, name)
    instance.save()
    print(f"instance {args.kind}{f' {name}' if name else ''} {installation_id} (database {instance.database})")
    print(f"migrated to {_migrate(instance)}")
    _create_factory_and_station(instance, args.factory_code, args.factory_name, args.station_code, args.station_name)
    print("OK setup")


def _create_factory_and_station(instance: Instance, factory_code: str, factory_name: str, station_code: str, station_name: str) -> None:
    from app.application import product_configuration, stations  # noqa: PLC0415

    _, database = _open(instance, require_head=True)
    try:
        existing = [f for f in product_configuration.list_factories(database) if f.code == factory_code]
        if not existing:
            product_configuration.create_factory(database, code=factory_code, name=factory_name)
            print(f"created Factory {factory_code}")
        try:
            _, credential = stations.add_station(database, factory_code=factory_code, code=station_code, name=station_name)
            print(f"created station {station_code}")
        except stations.StationCodeTakenError:
            credential = stations.issue_credential(database, factory_code=factory_code, code=station_code)
            print(f"re-keyed existing station {station_code}")
        _write_credential(instance, credential)
        del credential
        print("station credential stored for the client (DPAPI, this Windows account)")
    finally:
        database.dispose()


# --- serve ----------------------------------------------------------------------------


class _RotatingLog(io.TextIOBase):
    """The backend's JSON log lines, in `backend.log`, rotated by size (backend.log.1 ... .N)."""

    def __init__(self, directory: Path) -> None:
        directory.mkdir(parents=True, exist_ok=True)
        self._path = directory / "backend.log"
        self._lock = threading.Lock()
        self._file = open(self._path, "a", encoding="utf-8")  # noqa: SIM115

    def write(self, text: str) -> int:
        with self._lock:
            if self._file.tell() + len(text) > _LOG_MAX_BYTES:
                self._rotate()
            written = self._file.write(text)
            self._file.flush()
            return written

    def _rotate(self) -> None:
        self._file.close()
        for index in range(_LOG_BACKUPS - 1, 0, -1):
            older = self._path.with_name(f"backend.log.{index}")
            if older.exists():
                older.replace(self._path.with_name(f"backend.log.{index + 1}"))
        self._path.replace(self._path.with_name("backend.log.1"))
        self._file = open(self._path, "a", encoding="utf-8")  # noqa: SIM115

    def flush(self) -> None:
        with self._lock:
            self._file.flush()


def _write_status(run_dir: Path, state: str, **extra: object) -> None:
    run_dir.mkdir(parents=True, exist_ok=True)
    path = run_dir / STATUS_FILE
    temporary = path.with_suffix(".tmp")
    temporary.write_text(json.dumps({"state": state, "at": datetime.now(UTC).isoformat(), **extra}), encoding="utf-8")
    temporary.replace(path)


def _parent_alive(pid: int | None) -> Callable[[], bool]:
    if pid is None or sys.platform != "win32":
        return lambda: True
    import ctypes  # noqa: PLC0415

    kernel32 = ctypes.windll.kernel32  # type: ignore[attr-defined]
    handle = kernel32.OpenProcess(0x00100000, False, pid)  # SYNCHRONIZE
    if not handle:
        return lambda: False
    return lambda: kernel32.WaitForSingleObject(handle, 0) != 0  # WAIT_OBJECT_0: the parent has exited


def cmd_serve(args: argparse.Namespace) -> None:
    instance = Instance.load(Instance.check_root(args.instance_root))
    run_dir = instance.run_dir
    run_dir.mkdir(parents=True, exist_ok=True)
    stop_file = run_dir / STOP_FILE
    if stop_file.exists():
        stop_file.unlink()  # a stale request from an earlier run must not stop this one
    log = _RotatingLog(instance.log_dir)
    sys.stderr = log
    _write_status(run_dir, "checking")
    try:
        settings, database = _open(instance, require_head=True)
        database.dispose()  # the application builds its own pool
        listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):  # Windows: no sharing with a wildcard listener
            listener.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        try:
            listener.bind(("127.0.0.1", settings.port))
        except OSError:
            listener.close()
            raise InstanceRefused(f"port {settings.port} on 127.0.0.1 is already in use") from None
    except InstanceRefused as exc:
        _write_status(run_dir, "refused", reason=str(exc))
        _refuse(str(exc))

    import uvicorn  # noqa: PLC0415

    from app.main import create_app  # noqa: PLC0415

    server = uvicorn.Server(uvicorn.Config(
        create_app(settings, instance=instance), log_config=None, access_log=False, proxy_headers=False,
        loop="asyncio", http="h11", ws="none"))
    thread = threading.Thread(target=server.run, kwargs={"sockets": [listener]}, daemon=True)
    thread.start()
    deadline = time.monotonic() + _STARTUP_SECONDS
    while not server.started:
        if not thread.is_alive() or time.monotonic() > deadline:
            server.should_exit = True
            listener.close()
            _write_status(run_dir, "refused", reason="the backend did not start")
            _refuse("the backend did not start")
        time.sleep(0.05)
    _write_status(run_dir, "serving", port=settings.port, kind=instance.kind)
    print(f"SERVING 127.0.0.1:{settings.port}", flush=True)

    parent_alive = _parent_alive(args.parent_pid)
    reason = "stopped"
    try:
        while thread.is_alive():
            if stop_file.exists():
                reason = "stop file"
                break
            if not parent_alive():
                reason = "launcher exited"
                break
            time.sleep(0.5)
    except KeyboardInterrupt:
        reason = "interrupted"
    _write_status(run_dir, "stopping", reason=reason)
    # Graceful: uvicorn finishes the requests in progress, then the lifespan disposes the pool.
    server.should_exit = True
    thread.join(timeout=_GRACEFUL_SECONDS)
    listener.close()
    try:
        stop_file.unlink()
    except FileNotFoundError:
        pass
    _write_status(run_dir, "stopped", reason=reason, graceful=not thread.is_alive())
    print(f"STOPPED {reason}", flush=True)


# --- management -----------------------------------------------------------------------


def _with_database(args: argparse.Namespace, action: Callable[..., None]) -> None:
    from app.application.product_configuration import ProductConfigurationError  # noqa: PLC0415
    from app.application.stations import StationError  # noqa: PLC0415
    from app.domain.product_configuration import InvalidConfigurationValueError  # noqa: PLC0415
    from sqlalchemy.exc import SQLAlchemyError  # noqa: PLC0415

    instance = Instance.load(Instance.check_root(args.instance_root))
    _, database = _open(instance, require_head=True)
    try:
        action(instance, database)
    except (StationError, ProductConfigurationError, InvalidConfigurationValueError) as exc:
        _refuse(str(exc))
    finally:
        database.dispose()


def cmd_migrate(args: argparse.Namespace) -> None:
    instance = Instance.load(Instance.check_root(args.instance_root))
    print(f"OK migrated to {_migrate(instance, pg_bin=args.pg_bin)}")


def cmd_backup(args: argparse.Namespace) -> None:
    from app.ops.backup import create_backup  # noqa: PLC0415

    instance = Instance.load(Instance.check_root(args.instance_root))
    _, database = _open(instance, require_head=False)
    try:
        destination = Path(args.directory) if args.directory else instance.root / "backups" / datetime.now(UTC).strftime("%Y%m%dT%H%M%S%fZ")
        create_backup(instance, database, destination, pg_bin=args.pg_bin)
        print(f"OK database-only backup: {destination}")
        print("Keep this private. DPAPI secrets, client settings and interlocks are NOT included; archive is NOT encrypted.")
    finally:
        database.dispose()


def cmd_restore(args: argparse.Namespace) -> None:
    from app.ops.backup import restore_backup  # noqa: PLC0415

    instance = Instance.load(Instance.check_root(args.instance_root))
    _, database = _open(instance, require_head=False)
    try:
        safety = restore_backup(instance, database, Path(args.directory), confirmation=args.confirm_installation, pg_bin=args.pg_bin)
        print(f"OK same-instance, same-schema database restore; before-restore backup: {safety}")
        print("Client settings, credentials and interlocks were not restored. History and deduplication now reflect the backup time.")
    finally:
        database.dispose()


def cmd_factory_add(args: argparse.Namespace) -> None:
    from app.application import product_configuration  # noqa: PLC0415

    def run(instance: Instance, database) -> None:  # type: ignore[no-untyped-def]
        product_configuration.create_factory(database, code=args.code, name=args.name)
        print(f"OK created Factory {args.code}")

    _with_database(args, run)


def cmd_station_add(args: argparse.Namespace) -> None:
    from app.application import stations  # noqa: PLC0415

    def run(instance: Instance, database) -> None:  # type: ignore[no-untyped-def]
        target = _credential_target(instance, args.credential_file)
        if target.exists() and not args.replace:
            raise InstanceRefused("a credential is already stored there; pass --replace or name another --credential-file")
        _, credential = stations.add_station(database, factory_code=args.factory_code, code=args.code, name=args.name)
        _write_credential(instance, credential, target)
        print(f"OK created station {args.code}; credential stored for its client (DPAPI, this Windows account)")

    _with_database(args, run)


def cmd_station_rekey(args: argparse.Namespace) -> None:
    from app.application import stations  # noqa: PLC0415

    def run(instance: Instance, database) -> None:  # type: ignore[no-untyped-def]
        target = _credential_target(instance, args.credential_file)
        credential = stations.issue_credential(database, factory_code=args.factory_code, code=args.code)
        _write_credential(instance, credential, target)
        print(f"OK re-keyed station {args.code}; the previous credential no longer works")

    _with_database(args, run)


def cmd_station_revoke(args: argparse.Namespace) -> None:
    from app.application import stations  # noqa: PLC0415

    def run(instance: Instance, database) -> None:  # type: ignore[no-untyped-def]
        revoked = stations.revoke(database, factory_code=args.factory_code, code=args.code, disable=args.disable)
        print(f"OK revoked {revoked} credential(s) of station {args.code}" + ("; station disabled" if args.disable else ""))

    _with_database(args, run)


def cmd_station_list(args: argparse.Namespace) -> None:
    from app.application import stations  # noqa: PLC0415

    def run(instance: Instance, database) -> None:  # type: ignore[no-untyped-def]
        for s in stations.list_stations(database):
            state = "DISABLED" if s.disabled_at else ("ACTIVE" if s.has_active_credential else "NO CREDENTIAL")
            print(f"{s.factory_code}\t{s.code}\t{state}\t{s.name}")
        print("OK")

    _with_database(args, run)


def _account_input():
    try:
        body = json.loads(sys.stdin.readline())
        if not isinstance(body, dict):
            raise ValueError()
        return body
    except (ValueError, TypeError):
        raise InstanceRefused("account input must be one JSON object on stdin") from None


def cmd_account_add(args):
    from app.application import accounts
    from app.infrastructure.models import Factory
    from sqlalchemy import select
    body = _account_input()
    def run(instance, database):
        with database.session() as session:
            factory_id = session.scalar(select(Factory.id).where(Factory.code == args.factory_code))
        if factory_id is None:
            raise InstanceRefused("Factory not found")
        accounts.create_user(database, None, factory_id, body.get("username"), body.get("display_name"),
            args.role, body.get("password"))
        print("OK account created")
    _with_database(args, run)


def cmd_account_list(args):
    from app.infrastructure.models import UserAccount
    from sqlalchemy import select
    def run(instance, database):
        with database.session() as session:
            for row in session.scalars(select(UserAccount).order_by(UserAccount.username_key)):
                print(f"{row.username}\t{row.role}\t{row.factory_id or '-'}\t{'ACTIVE' if row.active else 'DISABLED'}")
        print("OK")
    _with_database(args, run)


def cmd_account_unlock(args):
    from app.application import accounts
    def run(instance, database):
        accounts.management_unlock(database, args.username)
        print("OK account unlocked")
    _with_database(args, run)


def cmd_license_status(args):
    from datetime import UTC, datetime
    from app.application import license
    from app.infrastructure.machine_id import get_machine_id
    def run(instance, database):
        result = license.status(database, datetime.now(UTC), get_machine_id(), enforced=True)
        expires = result["expires_at"].isoformat() if result["expires_at"] else "-"
        print(f"machine_id	{result['machine_id'] or '-'}")
        print(f"state	{result['state']}")
        print(f"expires_at	{expires}")
        print("OK")
    _with_database(args, run)


def cmd_license_clock_reset(args):
    from datetime import UTC, datetime
    from app.application import license
    def run(instance, database):
        license.management_clock_reset(database, datetime.now(UTC))
        print("OK license clock accepted; the expiry is unchanged")
    _with_database(args, run)


def cmd_history_setting(args: argparse.Namespace) -> None:
    from app.application import history_setting  # noqa: PLC0415

    def run(instance: Instance, database) -> None:  # type: ignore[no-untyped-def]
        setting = history_setting.set_history_setting(database, enabled=args.enabled == "on")
        print(f"OK History recording {'ON' if setting.enabled else 'OFF'}")

    _with_database(args, run)


# --- SAP -> DN picklist import ----------------------------------------------------------


def cmd_sap_import(args: argparse.Namespace) -> None:
    from app.application import sap_import  # noqa: PLC0415

    def run(instance: Instance, database) -> None:  # type: ignore[no-untyped-def]
        try:
            if args.off:
                sap_import.disable(database, args.factory_code)
                print("OK SAP import OFF (folders kept)")
                return
            if not args.folder:
                raise InstanceRefused("give --folder <absolute incoming folder> or --off")
            row = sap_import.configure(database, args.factory_code, args.folder, args.processed, args.failed)
        except sap_import.SapImportError as exc:
            raise InstanceRefused(str(exc)) from None
        print(f"incoming	{row.incoming_folder}")
        print(f"processed	{row.processed_folder}")
        print(f"failed	{row.failed_folder}")
        print("OK SAP import ON: the folder is read every 60 seconds by the running backend")

    _with_database(args, run)


def cmd_sap_import_status(args: argparse.Namespace) -> None:
    from app.application import sap_import  # noqa: PLC0415

    def when(value) -> str:  # type: ignore[no-untyped-def]
        return value.astimezone(UTC).strftime("%Y-%m-%dT%H:%M:%SZ") if value else "-"

    def run(instance: Instance, database) -> None:  # type: ignore[no-untyped-def]
        for row in sap_import.management_status(database):
            state = ("ON" if row["enabled"] else "OFF") if row["configured"] else "NOT SET"
            print("	".join([row["factory_code"], state, row["incoming_folder"] or "-", row["processed_folder"] or "-",
                             row["failed_folder"] or "-", "polled " + when(row["last_poll_at"]),
                             "imported " + when(row["last_success_at"]), "error " + (row["last_error"] or "-"),
                             "file " + (row["last_file"] or "-"), f"mappings {row['mappings']}"]))
        print("OK")

    _with_database(args, run)


def cmd_sap_export(args: argparse.Namespace) -> None:
    from app.application import sap_export  # noqa: PLC0415

    def run(instance: Instance, database) -> None:  # type: ignore[no-untyped-def]
        try:
            if args.off:
                sap_export.disable(database, args.factory_code)
                print("OK automatic export OFF (settings kept)")
                return
            if not args.folder:
                raise InstanceRefused("give --folder <absolute outgoing folder>, or --off")
            staging = args.staging or str(instance.root / "sap-export-staging" / args.factory_code)
            row = sap_export.configure(database, args.factory_code, args.folder, staging, args.template,
                                       args.every_minutes, utc_offset_minutes=args.utc_offset_minutes)
        except sap_export.SapExportError as exc:
            raise InstanceRefused(str(exc)) from None
        print(f"outgoing	{row.outgoing_folder}")
        print(f"staging	{row.staging_folder}")
        when = f"every {row.interval_minutes} minutes" if row.mode == "INTERVAL" else "when a Batch is unlocked"
        print(f"OK automatic export ON: {when}; Smart Track never deletes files in the outgoing folder")

    _with_database(args, run)


def cmd_sap_export_status(args: argparse.Namespace) -> None:
    from app.application import sap_export  # noqa: PLC0415
    from app.application.template_export import zone_text  # noqa: PLC0415

    def when(value) -> str:  # type: ignore[no-untyped-def]
        return value.astimezone(UTC).strftime("%Y-%m-%dT%H:%M:%SZ") if value else "-"

    def run(instance: Instance, database) -> None:  # type: ignore[no-untyped-def]
        for row in sap_export.management_status(database):
            state = ("ON" if row["enabled"] else "OFF") if row["configured"] else "NOT SET"
            mode = "-" if not row["configured"] else (
                f"every {row['interval_minutes']} min" if row["mode"] == "INTERVAL" else "on unlock")
            columns = (f"columns history {zone_text(row['utc_offset_minutes'])}" if row["columns_from"] == "history"
                       else "template " + (row["template"] or "-"))
            print("	".join([row["factory_code"], state, mode, row["outgoing_folder"] or "-", row["staging_folder"] or "-",
                             columns, "ran " + when(row["last_run_at"]),
                             "exported " + when(row["last_success_at"]), "error " + (row["last_error"] or "-"),
                             "file " + (row["last_file"] or "-"), f"queued {row['pending_batches']}"]))
        print("OK")

    _with_database(args, run)


# --- PLC engineering record (client gates, no database) ---------------------------------

PLC_ENGINEERING_FILE = "plc-engineering.json"


def cmd_plc_engineering(args: argparse.Namespace) -> None:
    """Writes or shows the PLC engineering record the client reads at its next start.

    Two values of the client's existing write gates, with who set them:
    - field interface confirmed: the PLC engineer's readiness confirmation for controlled real writes on this
      machine (the PLC program acts on the Reject bit set to 1 and resets it itself; the PLC side is ready).
      An engineering confirmation, never an acceptance result.
    - Reject time window (ms): the factory's maximum time from scan capture to the Reject write; "unset" keeps
      real writes blocked. There is no default or example value.
    Neither value gives the real-write approval, which is given per start only (-ApproveRealPlcWrite).
    """
    instance = Instance.load(Instance.check_root(args.instance_root))
    path = instance.root / "client-state" / PLC_ENGINEERING_FILE
    if args.show:
        if not path.exists():
            print("no PLC engineering record: readiness confirmation not given, Reject time window not set")
        else:
            record = json.loads(path.read_text(encoding="utf-8"))
            window = record.get("RejectTimeWindowMilliseconds", 0)
            print(f"set {record.get('SetAtUtc')} by {record.get('ConfirmedBy')}: readiness confirmation"
                  f" {'GIVEN' if record.get('FieldInterfaceConfirmed') else 'NOT GIVEN'};"
                  f" Reject time window {str(window) + ' ms' if window else 'NOT SET'}")
        print("OK")
        return
    if args.field_interface_confirmed is None or args.reject_window_ms is None or not args.engineer:
        raise InstanceRefused("give --field-interface-confirmed yes|no, --reject-window-ms <factory value>|unset and --engineer <name>")
    engineer = args.engineer.strip()
    if not 1 <= len(engineer) <= 80 or any(ord(c) < 32 or 127 <= ord(c) < 160 for c in engineer):
        raise InstanceRefused("the engineer's name must be 1 to 80 printable characters")
    if args.reject_window_ms == "unset":
        window = 0
    elif args.reject_window_ms.isdigit() and 1 <= int(args.reject_window_ms) <= 600000:
        window = int(args.reject_window_ms)
    else:
        raise InstanceRefused("--reject-window-ms must be the factory's value in milliseconds (1-600000) or unset")
    record = {
        "Format": 1,
        "FieldInterfaceConfirmed": args.field_interface_confirmed == "yes",
        "RejectTimeWindowMilliseconds": window,
        "ConfirmedBy": engineer,
        "SetAtUtc": datetime.now(UTC).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name(path.name + ".tmp")
    temporary.write_text(json.dumps(record, indent=2, ensure_ascii=False), encoding="utf-8")
    temporary.replace(path)
    print(f"OK PLC engineering record set by {engineer}: readiness confirmation"
          f" {'GIVEN' if record['FieldInterfaceConfirmed'] else 'NOT GIVEN'}; Reject time window"
          f" {str(window) + ' ms' if window else 'NOT SET'}.")
    print("Restart the client to apply. No approval was given: real writes also need -ApproveRealPlcWrite at start.")


# --- installer-based installation (product-managed PostgreSQL) ---------------------------


def cmd_machine_setup(args: argparse.Namespace) -> None:
    from app.ops import machine  # noqa: PLC0415

    machine.machine_setup(args.program_data, args.pg_root, register_service=not args.no_service)
    print("OK machine-setup")


def cmd_machine_uninstall(args: argparse.Namespace) -> None:
    from app.ops import machine  # noqa: PLC0415

    machine.machine_uninstall(args.program_data)
    print("OK machine-uninstall")


def cmd_claim_managed(args: argparse.Namespace) -> None:
    """First start of the daily user: takes over the product database created by the installer.

    The application role's one-time password (installer, machine scope) is replaced by a new random
    password stored DPAPI for this Windows account only; the one-time key is then deleted, so the
    installation can be claimed once. Then: migrations, Factory, first station and its credential.
    """
    from sqlalchemy.exc import SQLAlchemyError  # noqa: PLC0415

    from app.infrastructure.database import Database, DatabaseError  # noqa: PLC0415
    from app.ops import machine  # noqa: PLC0415

    files = machine.MachineFiles(args.program_data)
    config = files.load()
    root = Instance.check_root(args.instance_root)
    if Instance.file(root).exists():
        _refuse("this Windows account has already initialised Smart Track V2")
    bootstrap = machine.read_bootstrap(files)
    instance = Instance(root, "production", config["installation_id"], config["port"], config["database_oid"], args.backend_port)
    new_password = secrets.token_urlsafe(32)
    database = Database(f"postgresql://{instance.role}:{bootstrap}@{DB_HOST}:{instance.db_port}/{instance.database}")
    try:
        with database.engine.connect() as connection:
            instance.verify(connection)
        # Stored first: if the change below fails, the one-time key still works and nothing is lost.
        dpapi.write_protected(Instance.password_file(root), new_password, dpapi.DATABASE_PASSWORD_ENTROPY)
        verifier = machine.scram_verifier(new_password)
        with database.engine.begin() as connection:
            # Driver-level statement: a verifier holds ":" and "$", which text() would read as bind parameters.
            # Only base64 characters, "$" and ":" are in it, never a quote.
            connection.exec_driver_sql("ALTER ROLE CURRENT_USER PASSWORD '" + verifier + "'")
    except (DatabaseError, SQLAlchemyError):
        raise InstanceRefused("the product database refused the first-use key (is the SmartTrackV2-PostgreSQL service running?)") from None
    finally:
        database.dispose()
        del bootstrap, new_password
    instance.save()
    machine.remove_bootstrap(files)
    print("database key taken over by this Windows account (DPAPI)")
    print(f"migrated to {_migrate(instance)}")
    _create_factory_and_station(instance, args.factory_code, args.factory_name, args.station_code, args.station_name)
    print("OK claim-managed")


def main(argv: list[str] | None = None) -> int:
    scrub_environment()
    # The launcher reads this output through a pipe as UTF-8 (Chinese Factory and station names). A frozen
    # executable ignores PYTHONIOENCODING, so a pipe is switched to UTF-8 here; a console keeps its own encoding.
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure") and not stream.isatty():
            stream.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(prog="app.ops", description=__doc__.splitlines()[0])
    parser.add_argument("--instance-root")
    commands = parser.add_subparsers(dest="command", required=True)

    setup = commands.add_parser("setup")
    setup.add_argument("--kind", choices=sorted(KINDS), required=True)
    setup.add_argument("--instance-name", help="optional: a further, separate installation of this kind")
    setup.add_argument("--db-port", type=int, default=5432)
    setup.add_argument("--backend-port", type=int, required=True)
    setup.add_argument("--factory-code", required=True)
    setup.add_argument("--factory-name", required=True)
    setup.add_argument("--station-code", required=True)
    setup.add_argument("--station-name", required=True)
    setup.set_defaults(run=cmd_setup)

    migration = commands.add_parser("migrate")
    migration.add_argument("--pg-bin", help="absolute PostgreSQL bin directory (auto-detected when omitted)")
    migration.set_defaults(run=cmd_migrate)

    backup = commands.add_parser("backup")
    backup.add_argument("--directory", help="absolute new output directory; defaults to this instance's backups folder")
    backup.add_argument("--pg-bin")
    backup.set_defaults(run=cmd_backup)

    restore = commands.add_parser("restore")
    restore.add_argument("--directory", required=True)
    restore.add_argument("--confirm-installation", required=True)
    restore.add_argument("--pg-bin")
    restore.set_defaults(run=cmd_restore)

    serve = commands.add_parser("serve")
    serve.add_argument("--parent-pid", type=int)
    serve.set_defaults(run=cmd_serve)

    factory = commands.add_parser("factory-add")
    factory.add_argument("--code", required=True)
    factory.add_argument("--name", required=True)
    factory.set_defaults(run=cmd_factory_add)

    add = commands.add_parser("station-add")
    add.add_argument("--factory-code", required=True)
    add.add_argument("--code", required=True)
    add.add_argument("--name", required=True)
    add.add_argument("--credential-file", help="absolute path of the client's credential file (default: this instance's client)")
    add.add_argument("--replace", action="store_true", help="replace a credential already stored there")
    add.set_defaults(run=cmd_station_add)

    rekey = commands.add_parser("station-rekey")
    rekey.add_argument("--factory-code", required=True)
    rekey.add_argument("--code", required=True)
    rekey.add_argument("--credential-file", help="absolute path of the client's credential file (default: this instance's client)")
    rekey.set_defaults(run=cmd_station_rekey)

    revoke = commands.add_parser("station-revoke")
    revoke.add_argument("--factory-code", required=True)
    revoke.add_argument("--code", required=True)
    revoke.add_argument("--disable", action="store_true")
    revoke.set_defaults(run=cmd_station_revoke)

    commands.add_parser("station-list").set_defaults(run=cmd_station_list)

    account_add = commands.add_parser("account-add")
    account_add.add_argument("--factory-code", required=True)
    account_add.add_argument("--role", choices=["FACTORY_ADMIN", "OPERATOR"], required=True)
    account_add.set_defaults(run=cmd_account_add)
    commands.add_parser("account-list").set_defaults(run=cmd_account_list)
    commands.add_parser("license-status").set_defaults(run=cmd_license_status)
    commands.add_parser("license-clock-reset").set_defaults(run=cmd_license_clock_reset)
    account_unlock = commands.add_parser("account-unlock")
    account_unlock.add_argument("--username", required=True)
    account_unlock.set_defaults(run=cmd_account_unlock)

    msetup = commands.add_parser("machine-setup")
    msetup.add_argument("--program-data", required=True)
    msetup.add_argument("--pg-root", required=True)
    msetup.add_argument("--no-service", action="store_true", help="component check only: no Windows service")
    msetup.set_defaults(run=cmd_machine_setup)

    muninstall = commands.add_parser("machine-uninstall")
    muninstall.add_argument("--program-data", required=True)
    muninstall.set_defaults(run=cmd_machine_uninstall)

    claim = commands.add_parser("claim-managed")
    claim.add_argument("--program-data", required=True)
    claim.add_argument("--backend-port", type=int, default=18090)
    claim.add_argument("--factory-code", required=True)
    claim.add_argument("--factory-name", required=True)
    claim.add_argument("--station-code", required=True)
    claim.add_argument("--station-name", required=True)
    claim.set_defaults(run=cmd_claim_managed)

    engineering = commands.add_parser("plc-engineering")
    engineering.add_argument("--show", action="store_true")
    engineering.add_argument("--field-interface-confirmed", choices=["yes", "no"])
    engineering.add_argument("--reject-window-ms")
    engineering.add_argument("--engineer")
    engineering.set_defaults(run=cmd_plc_engineering)

    sap = commands.add_parser("sap-import")
    sap.add_argument("--factory-code", required=True)
    sap.add_argument("--folder", help="absolute incoming folder (must exist)")
    sap.add_argument("--processed", help="absolute folder for imported files (default: 'processed' next to incoming)")
    sap.add_argument("--failed", help="absolute folder for refused files (default: 'failed' next to incoming)")
    sap.add_argument("--off", action="store_true", help="turn the import off; the folders are kept")
    sap.set_defaults(run=cmd_sap_import)
    commands.add_parser("sap-import-status").set_defaults(run=cmd_sap_import_status)
    export = commands.add_parser("sap-export")
    export.add_argument("--factory-code", required=True)
    export.add_argument("--folder", help="absolute outgoing folder (must exist)")
    export.add_argument("--template", help="optional CSV template name; omitted: History format with SAP columns")
    export.add_argument("--utc-offset-minutes", type=int, default=480,
                        help="History-format time offset, -720 to 840 in multiples of 15 (default: 480, UTC+08:00); templates use their own offset")
    export.add_argument("--staging", help="absolute staging folder on the same drive (default: in the instance folder)")
    export.add_argument("--every-minutes", type=int, help="export every N minutes instead of when a Batch is unlocked")
    export.add_argument("--off", action="store_true", help="turn the export off; the settings are kept")
    export.set_defaults(run=cmd_sap_export)
    commands.add_parser("sap-export-status").set_defaults(run=cmd_sap_export_status)

    history = commands.add_parser("history-setting")
    history.add_argument("--enabled", choices=["on", "off"], required=True)
    history.set_defaults(run=cmd_history_setting)

    args = parser.parse_args(argv)
    from app.application.accounts import AccountError  # noqa: PLC0415
    from app.application.product_configuration import ProductConfigurationError  # noqa: PLC0415
    from app.application.stations import StationError  # noqa: PLC0415
    from app.domain.product_configuration import InvalidConfigurationValueError  # noqa: PLC0415
    from sqlalchemy.exc import SQLAlchemyError  # noqa: PLC0415

    try:
        if args.command in {"serve", "migrate", "backup", "restore"}:
            from app.ops.backup import operation_lock  # noqa: PLC0415

            with operation_lock(Instance.check_root(args.instance_root)):
                args.run(args)
        else:
            args.run(args)
    except (InstanceRefused, dpapi.DpapiError, StationError, ProductConfigurationError, AccountError,
            InvalidConfigurationValueError) as exc:
        _refuse(str(exc))
    except OSError:
        _refuse("an operations file could not be accessed; no tool output or credential was logged")
    except SQLAlchemyError:
        _refuse("the database maintenance operation failed; no database error details or credentials were logged")
    return 0
