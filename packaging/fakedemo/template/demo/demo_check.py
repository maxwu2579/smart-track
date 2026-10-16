"""Read-only check of the Demo database. Run by Start-Demo.ps1 and Verify-Package.ps1.

INTERNAL FAKE DEMO - CANDIDATE - NOT PRODUCTION READY.

Reads the Demo database password on stdin. Verifies the exact Demo database
identity, the role's attributes, the schema (Alembic head 0008, exactly the
application tables) and the Fake-only backend settings. Changes nothing.
Prints `OK ...` and exits 0, or prints `REFUSED <reason>` and exits 3.
"""

from __future__ import annotations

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
)


def main() -> int:
    scrub_environment()
    try:
        password = read_password_from_stdin()
        instance = DemoInstance.load()
        demo_settings(instance, password)  # Fake-only invariants
        database = open_verified_database(instance, password, require_schema=True)
    except DemoRefused as exc:
        fail(str(exc))
    try:
        from sqlalchemy import text  # noqa: PLC0415

        with database.engine.connect() as connection:
            factories = connection.execute(text("SELECT count(*) FROM public.factories")).scalar_one()
            scans = connection.execute(text("SELECT count(*) FROM public.scan_decisions")).scalar_one()
    finally:
        database.dispose()
    print(f"OK database={DEMO_DATABASE} instance={instance.instance_id} schema=0008"
          f" tables={len(APPLICATION_TABLES)} factories={factories} scans={scans}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
