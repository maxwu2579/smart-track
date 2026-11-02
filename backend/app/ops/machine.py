"""The product-managed PostgreSQL of an installer-based installation (SmartTrackV2-Setup.exe).

The installer never touches an existing PostgreSQL: it creates a separate cluster owned by
this product, in `%ProgramData%\\SmartTrackV2\\pgsql-data`, on a free loopback port, run by
its own Windows service (NetworkService, automatic start). Files of this module:

    %ProgramData%\\SmartTrackV2\\
        machine.json                 port, service, installation ID; no secret
        pgsql-data\\                  the cluster (SYSTEM, Administrators, NetworkService only)
        secrets\\pg-admin.dpapi       superuser password (DPAPI machine scope; SYSTEM and Administrators only)
        bootstrap\\app-role.dpapi     one-time password of the application role (DPAPI machine scope;
                                     users may read and delete it) - removed by the first claim
        logs\\machine-setup.log       what was done; never a password

`machine-setup` (installer, elevated) creates or reuses the cluster and the service, and the
application role and database with the identity markers of a `production` instance.
`claim-managed` (the daily user, first start) changes the application role's password to a
new random one stored DPAPI for that user only, then migrates and creates the Factory and the
first station. So the elevated installer account never owns a credential the client uses.
`machine-uninstall` stops and unregisters the service; the cluster and every instance stay.
"""

import base64
import hashlib
import hmac
import json
import os
import secrets
import socket
import subprocess
import time
from datetime import UTC, datetime
from pathlib import Path

from app.ops import dpapi
from app.ops.instance import DB_HOST, MARKER, InstanceRefused, database_comment, names, new_installation_id

SERVICE_NAME = "SmartTrackV2-PostgreSQL"
PORT_RANGE = range(54330, 54400)
_KIND = "production"
# Well-known SIDs: never localised account names.
SID_SYSTEM, SID_ADMINS, SID_USERS, SID_NETWORK_SERVICE = "*S-1-5-18", "*S-1-5-32-544", "*S-1-5-32-545", "*S-1-5-20"


class MachineFiles:
    def __init__(self, program_data: str) -> None:
        root = Path(program_data)
        if not root.is_absolute():
            raise InstanceRefused("--program-data must be an absolute path")
        self.root = root
        self.config = root / "machine.json"
        self.data = root / "pgsql-data"
        self.admin_secret = root / "secrets" / "pg-admin.dpapi"
        self.bootstrap = root / "bootstrap" / "app-role.dpapi"
        self.log = root / "logs" / "machine-setup.log"

    def note(self, text: str) -> None:
        self.log.parent.mkdir(parents=True, exist_ok=True)
        with self.log.open("a", encoding="utf-8") as log:
            log.write(f"{datetime.now(UTC).isoformat(timespec='seconds')} {text}\n")
        print(text, flush=True)

    def load(self) -> dict:  # type: ignore[type-arg]
        try:
            config = json.loads(self.config.read_text(encoding="utf-8"))
        except FileNotFoundError:
            raise InstanceRefused("the product database is not installed on this computer (run SmartTrackV2-Setup.exe)") from None
        except (OSError, ValueError):
            raise InstanceRefused("the product database configuration cannot be read") from None
        if not isinstance(config, dict) or config.get("marker") != MARKER or not isinstance(config.get("port"), int):
            raise InstanceRefused("the product database configuration is not valid")
        return config


def scram_verifier(password: str, iterations: int = 4096) -> str:
    """The SCRAM-SHA-256 verifier PostgreSQL stores (RFC 5802/7677). Sent instead of the password, so the
    password itself never reaches the server, a statement or a server log."""
    salt = secrets.token_bytes(16)
    salted = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, iterations)
    stored_key = hashlib.sha256(hmac.new(salted, b"Client Key", hashlib.sha256).digest()).digest()
    server_key = hmac.new(salted, b"Server Key", hashlib.sha256).digest()

    def b64(raw: bytes) -> str:
        return base64.b64encode(raw).decode("ascii")

    return f"SCRAM-SHA-256${iterations}:{b64(salt)}${b64(stored_key)}:{b64(server_key)}"


def _run(args: list[str], *, stdin: str | None = None, check: bool = True) -> subprocess.CompletedProcess:  # type: ignore[type-arg]
    # Never a secret on a command line; output is not logged (it may name paths only).
    result = subprocess.run(args, input=stdin, capture_output=True, text=True, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if check and result.returncode != 0:
        raise InstanceRefused(f"{Path(args[0]).name} failed (exit {result.returncode})")
    return result


def _start_server(pg_root: Path, data: Path, server_log: Path) -> None:
    """pg_ctl start without pipes: the server inherits handles, so a captured pipe would never reach end-of-file."""
    result = subprocess.run(
        [str(pg_root / "bin" / "pg_ctl.exe"), "start", "-D", str(data), "-w", "-t", "60", "-l", str(server_log)],
        stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if result.returncode != 0:
        raise InstanceRefused(f"pg_ctl start failed (exit {result.returncode}); see {server_log.name}")


def _free_port() -> int:
    for port in PORT_RANGE:
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as probe:
            if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
                probe.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            try:
                probe.bind(("127.0.0.1", port))
            except OSError:
                continue
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as busy:
            busy.settimeout(0.2)
            if busy.connect_ex(("127.0.0.1", port)) != 0:
                return port
    raise InstanceRefused(f"no free port in {PORT_RANGE.start}-{PORT_RANGE.stop - 1} on 127.0.0.1")


def _restrict(path: Path, *grants: str) -> None:
    _run(["icacls", str(path), "/inheritance:r", "/grant:r", *grants, "/Q"])


def _service_state() -> str | None:
    result = _run(["sc.exe", "query", SERVICE_NAME], check=False)
    if result.returncode != 0:
        return None
    return "RUNNING" if "RUNNING" in result.stdout else "STOPPED"


def _wait_ready(pg_root: Path, port: int, seconds: int = 60) -> None:
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if _run([str(pg_root / "bin" / "pg_isready.exe"), "-h", DB_HOST, "-p", str(port)], check=False).returncode == 0:
            return
        time.sleep(1)
    raise InstanceRefused("the product database did not become ready")


def _ensure_service(files: MachineFiles, pg_root: Path, port: int) -> None:
    if _service_state() is None:
        _run([str(pg_root / "bin" / "pg_ctl.exe"), "register", "-N", SERVICE_NAME, "-U", "NT AUTHORITY\\NetworkService",
              "-D", str(files.data), "-S", "auto", "-w"])
        files.note(f"service {SERVICE_NAME} registered (automatic start, NetworkService)")
    if _service_state() != "RUNNING":
        _run(["sc.exe", "start", SERVICE_NAME], check=False)
    _wait_ready(pg_root, port)
    files.note(f"service {SERVICE_NAME} running on 127.0.0.1:{port}")


def machine_setup(program_data: str, pg_root_text: str, *, register_service: bool = True) -> None:
    files = MachineFiles(program_data)
    pg_root = Path(pg_root_text)
    if not (pg_root / "bin" / "postgres.exe").exists():
        raise InstanceRefused("the bundled PostgreSQL runtime is missing")
    files.root.mkdir(parents=True, exist_ok=True)

    if files.config.exists():
        # Upgrade or repair: the existing cluster, port, roles and passwords are kept as they are.
        config = files.load()
        if not (files.data / "PG_VERSION").exists():
            raise InstanceRefused("the product database configuration exists but its data folder does not; nothing was changed")
        files.note(f"existing product database kept (port {config['port']}, installation {config['installation_id']})")
        if register_service:
            _ensure_service(files, pg_root, config["port"])
        return
    if files.data.exists() and any(files.data.iterdir()):
        raise InstanceRefused("a data folder exists without its configuration; it is not taken over and nothing was changed")

    port = _free_port()
    installation_id = new_installation_id()
    database_name, role = names(_KIND, None)
    admin_password, bootstrap_password = secrets.token_urlsafe(32), secrets.token_urlsafe(32)
    files.note(f"creating the product database cluster (PostgreSQL {_pg_version(pg_root)}) on 127.0.0.1:{port}")

    # Trust only while this setup runs (loopback, free port, no service yet); scram-sha-256 before anyone can use it.
    _run([str(pg_root / "bin" / "initdb.exe"), "-D", str(files.data), "-U", "postgres", "-E", "UTF8", "--locale=C",
          "-A", "trust", "--no-instructions"])
    with (files.data / "postgresql.conf").open("a", encoding="utf-8") as conf:
        conf.write(
            "\n# Smart Track V2 (product-managed): this computer only\n"
            f"listen_addresses = '127.0.0.1'\nport = {port}\npassword_encryption = 'scram-sha-256'\n"
            "logging_collector = on\nlog_directory = 'log'\nlog_rotation_size = 10MB\nlog_truncate_on_rotation = on\n"
            "log_filename = 'postgresql-%a.log'\n")
    server_log = files.root / "logs" / "pgsql-setup.log"
    _start_server(pg_root, files.data, server_log)
    oid = 0
    try:
        import psycopg  # noqa: PLC0415
        from psycopg import sql  # noqa: PLC0415

        with psycopg.connect(host=DB_HOST, port=port, dbname="postgres", user="postgres", autocommit=True,
                             application_name="smart-track-machine-setup") as connection:
            # A failing statement must never be written to the server log with a password in it.
            connection.execute("SET log_min_error_statement = panic")
            connection.execute(sql.SQL("ALTER ROLE postgres PASSWORD {}").format(sql.Literal(scram_verifier(admin_password))))
            connection.execute(sql.SQL(
                "CREATE ROLE {} WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS"
                " CONNECTION LIMIT 20 PASSWORD {}").format(sql.Identifier(role), sql.Literal(scram_verifier(bootstrap_password))))
            connection.execute(sql.SQL("COMMENT ON ROLE {} IS {}").format(sql.Identifier(role), sql.Literal(f"{MARKER}:{_KIND}")))
            connection.execute(sql.SQL("CREATE DATABASE {} WITH OWNER {} ENCODING 'UTF8' TEMPLATE template0").format(
                sql.Identifier(database_name), sql.Identifier(role)))
            connection.execute(sql.SQL("COMMENT ON DATABASE {} IS {}").format(
                sql.Identifier(database_name), sql.Literal(database_comment(_KIND, installation_id))))
            connection.execute(sql.SQL("REVOKE ALL ON DATABASE {} FROM PUBLIC").format(sql.Identifier(database_name)))
            connection.execute(sql.SQL("GRANT CONNECT, TEMPORARY ON DATABASE {} TO {}").format(
                sql.Identifier(database_name), sql.Identifier(role)))
            oid = int(connection.execute("SELECT oid::bigint FROM pg_database WHERE datname = %s", (database_name,)).fetchone()[0])
    finally:
        _run([str(pg_root / "bin" / "pg_ctl.exe"), "stop", "-D", str(files.data), "-w", "-m", "fast"], check=False)
    (files.data / "pg_hba.conf").write_text(
        "# Smart Track V2 (product-managed): password (scram-sha-256) over loopback only; nothing else.\n"
        "host all all 127.0.0.1/32 scram-sha-256\nhost all all ::1/128 scram-sha-256\n", encoding="ascii")

    dpapi.write_protected(files.admin_secret, admin_password, dpapi.MANAGED_ADMIN_ENTROPY, machine=True)
    _restrict(files.admin_secret.parent, f"{SID_SYSTEM}:(OI)(CI)F", f"{SID_ADMINS}:(OI)(CI)F")
    dpapi.write_protected(files.bootstrap, bootstrap_password, dpapi.MANAGED_BOOTSTRAP_ENTROPY, machine=True)
    _restrict(files.bootstrap.parent, f"{SID_SYSTEM}:(OI)(CI)F", f"{SID_ADMINS}:(OI)(CI)F", f"{SID_USERS}:(OI)(CI)(RX,D)")
    del admin_password, bootstrap_password
    files.config.write_text(json.dumps({
        "marker": MARKER, "kind": _KIND, "installation_id": installation_id, "port": port, "database_oid": oid,
        "service": SERVICE_NAME, "data_dir": str(files.data), "postgresql": _pg_version(pg_root),
    }, indent=2), encoding="utf-8")
    files.note(f"product database created (installation {installation_id}); secrets stored with machine-scope DPAPI and ACLs")
    if register_service:
        _restrict(files.data, f"{SID_SYSTEM}:(OI)(CI)F", f"{SID_ADMINS}:(OI)(CI)F", f"{SID_NETWORK_SERVICE}:(OI)(CI)F")
        _ensure_service(files, pg_root, port)


def _pg_version(pg_root: Path) -> str:
    return _run([str(pg_root / "bin" / "postgres.exe"), "--version"]).stdout.strip().rsplit(" ", 1)[-1]


def machine_uninstall(program_data: str) -> None:
    """Stops and unregisters the service. The cluster, its secrets and every user instance are kept."""
    files = MachineFiles(program_data)
    if _service_state() is not None:
        _run(["sc.exe", "stop", SERVICE_NAME], check=False)
        deadline = time.monotonic() + 60
        while _service_state() == "RUNNING" and time.monotonic() < deadline:
            time.sleep(1)
        _run(["sc.exe", "delete", SERVICE_NAME], check=False)
        files.note(f"service {SERVICE_NAME} stopped and removed; the database in {files.data} is kept")
    else:
        files.note("no product database service to remove")


def read_bootstrap(files: MachineFiles) -> str:
    try:
        return dpapi.read_protected(files.bootstrap, dpapi.MANAGED_BOOTSTRAP_ENTROPY)
    except dpapi.DpapiError:
        raise InstanceRefused(
            "the product database was already initialised by another Windows account, or its first-use key is missing."
            " Initialisation is possible once per computer; ask the administrator.") from None


def remove_bootstrap(files: MachineFiles) -> None:
    try:
        os.remove(files.bootstrap)
    except FileNotFoundError:
        pass
