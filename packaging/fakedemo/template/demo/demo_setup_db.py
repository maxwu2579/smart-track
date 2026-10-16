"""Setup of the dedicated local Demo database. Run by scripts/Setup-Demo.ps1 only.

INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY.

Reads one JSON object on stdin (never on the command line):
    {"admin_user": ..., "admin_password": ..., "demo_password": ...,
     "db_port": 5432, "backend_port": 18080}

1. As the PostgreSQL administrator, on 127.0.0.1 only: creates (or, if it
   already carries the Demo marker, re-keys) the plain login role
   `smarttrack_fakedemo_user`, and creates the UTF-8 database
   `smarttrack_fakedemo` owned by it, marked with a new instance ID. A role or
   database of that name WITHOUT the Demo marker is refused, never taken over.
   Nothing is ever dropped.
2. As the Demo role: verifies the live connection, writes the marker row,
   applies the packaged Alembic migrations (0001-0008), verifies the schema,
   and loads the approved synthetic data if the database holds no data yet.
3. Writes %LOCALAPPDATA%\\SmartTrackV2-FakeDemo\\instance.json (no secret).

The administrator password is used for step 1 only and is never stored.
"""

from __future__ import annotations

import json
import re
import sys
import uuid

sys.dont_write_bytecode = True
from pathlib import Path  # noqa: E402

sys.path.insert(0, str(Path(__file__).resolve().parent))

from demo_common import (  # noqa: E402
    APPLICATION_TABLES,
    BACKEND_DIR,
    DEMO_DATABASE,
    DEMO_DB_HOST,
    DEMO_ROLE,
    MARKER,
    META_SCHEMA,
    META_TABLE,
    DemoInstance,
    DemoRefused,
    check_password_shape,
    database_comment,
    demo_settings,
    fail,
    instance_file,
    parse_database_comment,
    prepare_backend_import_path,
    public_tables,
    scrub_environment,
    verify_connected_role,
    verify_identity,
    verify_schema_ready,
)

_IDENTIFIER = re.compile(r"[A-Za-z_][A-Za-z0-9_]{0,62}")


def _admin_phase(admin_user: str, admin_password: str, demo_password: str, db_port: int) -> tuple[str, int]:
    import psycopg  # noqa: PLC0415
    from psycopg import sql  # noqa: PLC0415

    try:
        connection = psycopg.connect(
            host=DEMO_DB_HOST, port=db_port, dbname="postgres", user=admin_user,
            password=admin_password, connect_timeout=5, autocommit=True,
            application_name="smart-track-fakedemo-setup")
    except psycopg.Error:
        raise DemoRefused("could not log in to PostgreSQL on 127.0.0.1 as the administrator") from None
    with connection:
        server = connection.execute("SELECT host(inet_server_addr())").fetchone()[0]
        if server not in {"127.0.0.1", "::1"}:
            raise DemoRefused("the PostgreSQL server is not on the loopback interface")

        role = connection.execute(
            "SELECT rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls,"
            " shobj_description(oid, 'pg_authid') FROM pg_roles WHERE rolname = %s", (DEMO_ROLE,)).fetchone()
        if role is None:
            connection.execute(sql.SQL(
                "CREATE ROLE {} WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT"
                " NOREPLICATION NOBYPASSRLS CONNECTION LIMIT 20 PASSWORD {}").format(
                    sql.Identifier(DEMO_ROLE), sql.Literal(demo_password)))
            connection.execute(sql.SQL("COMMENT ON ROLE {} IS {}").format(
                sql.Identifier(DEMO_ROLE), sql.Literal(MARKER)))
            print(f"  created role {DEMO_ROLE}")
        else:
            elevated, comment = role
            if comment != MARKER:
                raise DemoRefused(f"a role named {DEMO_ROLE} exists but was not created by the Demo Setup; refusing")
            if elevated:
                raise DemoRefused(f"the role {DEMO_ROLE} has administrator attributes; refusing")
            connection.execute(sql.SQL("ALTER ROLE {} WITH LOGIN PASSWORD {}").format(
                sql.Identifier(DEMO_ROLE), sql.Literal(demo_password)))
            print(f"  re-keyed existing Demo role {DEMO_ROLE}")
        memberships = connection.execute(
            "SELECT count(*) FROM pg_auth_members m JOIN pg_roles r ON r.oid = m.member"
            " WHERE r.rolname = %s", (DEMO_ROLE,)).fetchone()[0]
        if memberships:
            raise DemoRefused(f"the role {DEMO_ROLE} is a member of other roles; refusing")

        database = connection.execute(
            "SELECT oid::bigint, pg_get_userbyid(datdba), shobj_description(oid, 'pg_database'),"
            " pg_encoding_to_char(encoding) FROM pg_database WHERE datname = %s", (DEMO_DATABASE,)).fetchone()
        if database is None:
            instance_id = str(uuid.uuid4())
            connection.execute(sql.SQL(
                "CREATE DATABASE {} WITH OWNER {} ENCODING 'UTF8' TEMPLATE template0").format(
                    sql.Identifier(DEMO_DATABASE), sql.Identifier(DEMO_ROLE)))
            connection.execute(sql.SQL("COMMENT ON DATABASE {} IS {}").format(
                sql.Identifier(DEMO_DATABASE), sql.Literal(database_comment(instance_id))))
            connection.execute(sql.SQL("REVOKE ALL ON DATABASE {} FROM PUBLIC").format(sql.Identifier(DEMO_DATABASE)))
            connection.execute(sql.SQL("GRANT CONNECT, TEMPORARY ON DATABASE {} TO {}").format(
                sql.Identifier(DEMO_DATABASE), sql.Identifier(DEMO_ROLE)))
            oid = connection.execute(
                "SELECT oid::bigint FROM pg_database WHERE datname = %s", (DEMO_DATABASE,)).fetchone()[0]
            print(f"  created database {DEMO_DATABASE}")
        else:
            oid, owner, comment, encoding = database
            instance_id = parse_database_comment(comment)
            if instance_id is None:
                raise DemoRefused(f"a database named {DEMO_DATABASE} exists but was not created by the Demo Setup; refusing")
            if owner != DEMO_ROLE:
                raise DemoRefused(f"the database {DEMO_DATABASE} is not owned by {DEMO_ROLE}; refusing")
            if encoding != "UTF8":
                raise DemoRefused(f"the database {DEMO_DATABASE} is not UTF-8; refusing")
            print(f"  reusing existing Demo database {DEMO_DATABASE}")
    return instance_id, int(oid)


def _demo_phase(instance: DemoInstance, demo_password: str) -> None:
    prepare_backend_import_path()
    from alembic import command  # noqa: PLC0415
    from alembic.config import Config  # noqa: PLC0415
    from sqlalchemy import text  # noqa: PLC0415

    from app.infrastructure.database import Database  # noqa: PLC0415

    settings = demo_settings(instance, demo_password)
    database = Database(settings.database_url)
    try:
        with database.engine.begin() as connection:
            verify_connected_role(connection)
            connection.execute(text(f"CREATE SCHEMA IF NOT EXISTS {META_SCHEMA}"))
            connection.execute(text(
                f"CREATE TABLE IF NOT EXISTS {META_SCHEMA}.{META_TABLE} ("
                " singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),"
                " marker text NOT NULL, instance_id uuid NOT NULL,"
                " created_at timestamptz NOT NULL DEFAULT now())"))
            connection.execute(text(
                f"INSERT INTO {META_SCHEMA}.{META_TABLE} (marker, instance_id) VALUES (:m, :i)"
                " ON CONFLICT (singleton) DO NOTHING"), {"m": MARKER, "i": instance.instance_id})
        with database.engine.connect() as connection:
            verify_identity(connection, instance)
            unknown = public_tables(connection) - set(APPLICATION_TABLES) - {"alembic_version"}
            if unknown:
                raise DemoRefused("the Demo database holds tables this package does not know; refusing to migrate")

        config = Config(str(BACKEND_DIR / "alembic.ini"))
        config.attributes["settings"] = settings
        print("  applying migrations 0001-0008 ...")
        command.upgrade(config, "head")

        with database.engine.connect() as connection:
            verify_identity(connection, instance)
            verify_schema_ready(connection)
            rows = sum(connection.execute(text(f"SELECT count(*) FROM public.{table}")).scalar_one()
                       for table in APPLICATION_TABLES)
    finally:
        database.dispose()

    if rows == 0:
        from demo_seed import seed_through_backend  # noqa: PLC0415

        counts = seed_through_backend(settings)
        print(f"  loaded approved synthetic data: {json.dumps(counts)}")
    else:
        print("  existing Demo data kept (use Reset-DEMO to restore the approved synthetic data)")


def main() -> int:
    scrub_environment()
    try:
        request = json.loads(sys.stdin.readline())
        admin_user = request["admin_user"]
        admin_password = request["admin_password"]
        demo_password = check_password_shape(request["demo_password"])
        db_port = int(request["db_port"])
        backend_port = int(request["backend_port"])
    except (ValueError, KeyError, TypeError):
        fail("the Setup request is malformed")
    except DemoRefused as exc:
        fail(str(exc))
    if not isinstance(admin_user, str) or not _IDENTIFIER.fullmatch(admin_user):
        fail("the administrator role name is not a plain identifier")
    if admin_user in {DEMO_ROLE}:
        fail("the administrator role must not be the Demo role")
    try:
        instance_id, oid = _admin_phase(admin_user, admin_password, demo_password, db_port)
        del admin_password
        instance = DemoInstance(instance_id, oid, db_port, backend_port)
        DemoInstance.from_dict(instance.to_dict())  # same validation as every later load
        _demo_phase(instance, demo_password)
    except DemoRefused as exc:
        fail(str(exc))
    except Exception as exc:  # noqa: BLE001 - driver text may name host or user: type only
        from alembic.util import CommandError  # noqa: PLC0415

        if isinstance(exc, CommandError):  # fixed text by migrations/env.py
            fail(f"migration failed: {exc}")
        fail(f"Setup failed ({type(exc).__name__}); nothing was dropped. Run Setup-DEMO again.")
    path = instance_file()
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_suffix(".tmp")
    temporary.write_text(json.dumps(instance.to_dict(), indent=2), encoding="utf-8")
    temporary.replace(path)
    print(f"OK instance {instance.instance_id}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
