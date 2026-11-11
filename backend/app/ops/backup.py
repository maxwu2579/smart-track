"""Database-only recovery for the same verified instance. Never logs libpq secrets.

Archives are sensitive business data (including station credential hashes), not encrypted.
They do not replace the Windows-account-bound DPAPI files or client interlock state.
"""

import csv
import hashlib
import json
import os
import subprocess
import sys
from contextlib import contextmanager
from datetime import UTC, datetime
from pathlib import Path

from sqlalchemy import text

from app.ops import dpapi
from app.ops.instance import DB_HOST, Instance, InstanceRefused


@contextmanager
def operation_lock(root: Path):
    """Held by serve/migrate/backup/restore; no restore while this backend serves."""
    root.mkdir(parents=True, exist_ok=True)
    with (root / "database-operation.lock").open("a+b") as handle:
        handle.seek(0)
        if os.name == "nt":
            import msvcrt

            if os.fstat(handle.fileno()).st_size == 0:
                handle.write(b"0")
                handle.flush()
            handle.seek(0)
            try:
                msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
            except OSError:
                raise InstanceRefused("stop this instance's backend before database maintenance") from None
            try:
                yield
            finally:
                handle.seek(0)
                msvcrt.locking(handle.fileno(), msvcrt.LK_UNLCK, 1)
        else:
            import fcntl

            try:
                fcntl.flock(handle, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except OSError:
                raise InstanceRefused("stop this instance's backend before database maintenance") from None
            yield


def tools_directory(explicit: str | None = None) -> Path:
    candidates = []
    if explicit:
        if not Path(explicit).is_absolute():
            raise InstanceRefused("--pg-bin must be an absolute directory")
        candidates.append(Path(explicit))
    else:
        # Frozen backend lives in app/backend/SmartTrack.Backend/; runtime in app/pgsql/.
        if getattr(sys, "frozen", False):
            candidates.append(Path(sys.executable).resolve().parents[2] / "pgsql" / "bin")
        base = Path(os.environ.get("ProgramFiles", "C:/Program Files")) / "PostgreSQL"
        if base.exists():
            candidates.extend(sorted(base.glob("*/bin"), reverse=True))
    suffix = ".exe" if os.name == "nt" else ""
    for folder in candidates:
        if all((folder / (name + suffix)).is_file() for name in ("pg_dump", "pg_restore")):
            return folder.resolve()
    raise InstanceRefused("PostgreSQL backup tools not found; supply --pg-bin (no migration was started)")


def _run(instance: Instance, folder: Path, tool: str, arguments: list[str], *, connect: bool = True) -> None:
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("PG")}
    env["PGCONNECT_TIMEOUT"] = "5"
    env["PGAPPNAME"] = "smart-track-maintenance"
    if connect:
        env["PGPASSWORD"] = dpapi.read_protected(Instance.password_file(instance.root), dpapi.DATABASE_PASSWORD_ENTROPY)
    executable = folder / (tool + (".exe" if os.name == "nt" else ""))
    connection = ["--host", DB_HOST, "--port", str(instance.db_port), "--username", instance.role, "--dbname", instance.database] if connect else []
    try:
        result = subprocess.run(
            [str(executable), *connection, *arguments], env=env, stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=1800,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0), check=False,
        )
    except (OSError, subprocess.TimeoutExpired):
        raise InstanceRefused(f"{tool} could not complete; no tool output or secret was logged") from None
    finally:
        env.pop("PGPASSWORD", None)
    if result.returncode:
        raise InstanceRefused(f"{tool} failed (exit {result.returncode}); operation not confirmed")


def heads(connection) -> list[str]:
    exists = connection.execute(text("SELECT to_regclass('public.alembic_version') IS NOT NULL")).scalar_one()
    return sorted(connection.execute(text("SELECT version_num FROM public.alembic_version")).scalars()) if exists else []


def _tables(connection) -> list[str]:
    return list(connection.execute(text("SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename")).scalars())


def _quiet(connection) -> None:
    count = connection.execute(text(
        "SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid()"
    )).scalar_one()
    if count:
        raise InstanceRefused("other database sessions exist; stop the backend and clients before maintenance")


def _digest(path: Path) -> str:
    with path.open("rb") as handle:
        return hashlib.file_digest(handle, "sha256").hexdigest()


def _private_directory(path: Path) -> None:
    if os.name != "nt":
        path.chmod(0o700)
        return
    system = Path(os.environ.get("SystemRoot", "C:/Windows")) / "System32"
    try:
        identity = subprocess.run([str(system / "whoami.exe"), "/user", "/fo", "csv", "/nh"],
                                  capture_output=True, text=True, check=True,
                                  creationflags=subprocess.CREATE_NO_WINDOW)
        sid = next(csv.reader(identity.stdout.strip().splitlines()))[1]
        if not sid.startswith("S-1-"):
            raise ValueError()
        subprocess.run([str(system / "icacls.exe"), str(path), "/inheritance:r", "/grant:r",
                        f"*{sid}:(OI)(CI)F", "*S-1-5-18:(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F", "/Q"],
                       check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                       creationflags=subprocess.CREATE_NO_WINDOW)
    except (OSError, ValueError, IndexError, subprocess.CalledProcessError):
        raise InstanceRefused("backup directory permissions could not be restricted; no dump was created") from None


def create_backup(instance: Instance, database, output: Path, *, pg_bin: str | None = None,
                  allow_other_sessions: bool = False) -> Path:
    """Dump the database into the new folder `output`, with a manifest written last.

    Management commands require a quiet database. `allow_other_sessions` is only for the running backend
    itself (before it clears production data), whose own pool holds other sessions: pg_dump reads one
    consistent snapshot either way.
    """
    if not output.is_absolute():
        raise InstanceRefused("backup directory must be an absolute new path")
    folder = tools_directory(pg_bin)
    with database.engine.connect() as connection:
        instance.verify(connection)
        if not allow_other_sessions:
            _quiet(connection)
        revisions, tables = heads(connection), _tables(connection)
    try:
        output.mkdir(parents=True, exist_ok=False)
        _private_directory(output)
        dump = output / "database.dump"
        _run(instance, folder, "pg_dump", ["--format=custom", "--no-owner", "--no-privileges", "--file", str(dump)])
        _run(instance, folder, "pg_restore", ["--list", str(dump)], connect=False)
        with dump.open("r+b") as handle:
            os.fsync(handle.fileno())
        manifest = {
            "format": 1, "installation_id": instance.installation_id, "kind": instance.kind,
            "database": instance.database, "role": instance.role, "database_oid": instance.database_oid,
            "schema_heads": revisions, "tables": tables, "sha256": _digest(dump),
            "created_at_utc": datetime.now(UTC).isoformat(), "scope": "database-only",
        }
        # A manifest appears only after dump and archive-list validation succeed.
        with (output / "manifest.json").open("x", encoding="utf-8") as handle:
            json.dump(manifest, handle, indent=2)
            handle.flush()
            os.fsync(handle.fileno())
    except OSError:
        raise InstanceRefused("backup files could not be created; choose a new writable directory") from None
    return output


def validate_backup(instance: Instance, source: Path) -> tuple[dict, Path]:
    try:
        if not source.is_absolute():
            raise ValueError()
        raw = json.loads((source / "manifest.json").read_text(encoding="utf-8"))
        if not isinstance(raw, dict) or raw.get("format") != 1 or raw.get("scope") != "database-only":
            raise ValueError()
        for key, expected in {
            "installation_id": instance.installation_id, "kind": instance.kind,
            "database": instance.database, "role": instance.role, "database_oid": instance.database_oid,
        }.items():
            if raw.get(key) != expected:
                raise ValueError()
        dump = source / "database.dump"
        if raw.get("sha256") != _digest(dump) or not isinstance(raw.get("schema_heads"), list) or not isinstance(raw.get("tables"), list):
            raise ValueError()
        return raw, dump
    except (OSError, ValueError, TypeError):
        raise InstanceRefused("backup is incomplete, damaged or belongs to another instance; nothing restored") from None


def restore_backup(instance: Instance, database, source: Path, *, confirmation: str, pg_bin: str | None = None) -> Path:
    if confirmation != instance.installation_id:
        raise InstanceRefused("restore requires --confirm-installation with this installation ID")
    manifest, dump = validate_backup(instance, source)
    folder = tools_directory(pg_bin)
    with database.engine.connect() as connection:
        instance.verify(connection)
        _quiet(connection)
        # This first version deliberately refuses schema rollback and different table sets.
        if heads(connection) != manifest["schema_heads"] or _tables(connection) != manifest["tables"]:
            raise InstanceRefused("restore requires the same schema revision and table set; cross-version rollback is not supported")
    _run(instance, folder, "pg_restore", ["--list", str(dump)], connect=False)
    safety = instance.root / "backups" / ("before-restore-" + datetime.now(UTC).strftime("%Y%m%dT%H%M%S%fZ"))
    create_backup(instance, database, safety, pg_bin=str(folder))
    _run(instance, folder, "pg_restore", [
        "--clean", "--if-exists", "--no-owner", "--no-privileges", "--single-transaction", "--exit-on-error", str(dump),
    ])
    with database.engine.connect() as connection:
        instance.verify(connection)
        if heads(connection) != manifest["schema_heads"]:
            raise InstanceRefused("restore verification failed; preserve the before-restore backup")
    return safety
