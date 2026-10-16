"""Guarded reset of the Demo data. Run by scripts/Reset-Demo.ps1 only, after explicit confirmation.

INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY.

Reads the Demo database password on stdin. Requires
    --confirm-database smarttrack_fakedemo --confirm-instance <instance id>
to repeat exactly what the operator confirmed. Then, and only if every check
passes:

1. verifies the exact Demo database identity, the role's attributes, that the
   role owns every application table, and the schema (head 0008, exactly the
   application tables);
2. refuses while any other session is connected to the Demo database (the Demo
   backend must be stopped first);
3. in one transaction, empties exactly the fixed list of application tables in
   schema `public` of that database (never alembic_version, never the marker,
   never another schema, never a DROP);
4. loads the approved synthetic data (seed_data.json) through the backend API.
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent))

from demo_common import (  # noqa: E402
    APPLICATION_TABLES,
    DEMO_DATABASE,
    DemoInstance,
    DemoRefused,
    demo_settings,
    fail,
    open_verified_database,
    read_password_from_stdin,
    scrub_environment,
    verify_identity,
    verify_schema_ready,
)


def main() -> int:
    parser = argparse.ArgumentParser(description="Guarded Demo reset")
    parser.add_argument("--confirm-database", required=True)
    parser.add_argument("--confirm-instance", required=True)
    args = parser.parse_args()

    scrub_environment()
    try:
        password = read_password_from_stdin()
        instance = DemoInstance.load()
        if args.confirm_database != DEMO_DATABASE or args.confirm_instance != instance.instance_id:
            raise DemoRefused("the confirmation does not name this Demo database and instance")
        settings = demo_settings(instance, password)
        database = open_verified_database(instance, password, require_schema=True)
    except DemoRefused as exc:
        fail(str(exc))

    from sqlalchemy import text  # noqa: PLC0415

    try:
        with database.engine.begin() as connection:
            # Checked again inside the transaction that empties the tables.
            verify_identity(connection, instance)
            verify_schema_ready(connection)
            others = connection.execute(text(
                "SELECT count(*) FROM pg_stat_activity"
                " WHERE datname = current_database() AND pid <> pg_backend_pid()")).scalar_one()
            if others:
                raise DemoRefused("other sessions are connected to the Demo database; run Stop-DEMO first")
            tables = ", ".join(f'public."{table}"' for table in APPLICATION_TABLES)
            connection.execute(text(f"TRUNCATE {tables} RESTART IDENTITY"))
            left = sum(connection.execute(text(f'SELECT count(*) FROM public."{table}"')).scalar_one()
                       for table in APPLICATION_TABLES)
            if left:
                raise DemoRefused("the Demo tables were not emptied; nothing was changed")
    except DemoRefused as exc:
        fail(f"{exc} (the transaction was rolled back)")
    except Exception as exc:  # noqa: BLE001 - driver text may name host or user: type only
        fail(f"reset failed ({type(exc).__name__}); the transaction was rolled back")
    finally:
        database.dispose()
    print("  Demo tables emptied")

    try:
        from demo_seed import seed_through_backend  # noqa: PLC0415

        counts = seed_through_backend(settings)
    except DemoRefused as exc:
        fail(f"{exc}. The Demo tables are empty; run Reset-DEMO again.")
    print(f"OK approved synthetic data restored: {json.dumps(counts)}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
