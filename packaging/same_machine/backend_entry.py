"""Frozen entry of the same-machine backend (SmartTrack.Backend.exe).

    SmartTrack.Backend.exe ops --instance-root <folder> <command> ...   management commands (app.ops)
    SmartTrack.Backend.exe --self-check                                 offline check; no database, no device

Everything runs through app.ops: setup, migrations, serving and management. There is
no other way to start the server, so it always runs with the instance's verified
production configuration. The internal Fake endpoints are never mounted.
"""

import json
import sys


def _self_check() -> int:
    # Imports the dynamic dependencies and reads the packaged migrations, without a database.
    import openpyxl  # noqa: F401
    import psycopg  # noqa: F401
    import psycopg_binary  # noqa: F401
    from alembic.script import ScriptDirectory

    from app.config import load_settings
    from app.main import create_app
    from app.ops import cli

    heads = ScriptDirectory.from_config(cli._alembic_config(None)).get_heads()
    settings = load_settings(_env_file=None, environment="production", installation_id="stv2-self-check")
    paths = sorted(create_app(settings).openapi().get("paths", {}))
    print(json.dumps({
        "frozen": bool(getattr(sys, "frozen", False)),
        "migration_heads": heads,
        "internal_fake_routes": [p for p in paths if "/internal/" in p],
        "station_routes": [p for p in paths if p in ("/api/v1/scan-events", "/api/v1/reject-requests/{source_event_id}/dispatch-start")],
        "database_configured": settings.database_url is not None,
    }))
    return 0


def main() -> int:
    if len(sys.argv) >= 2 and sys.argv[1] == "ops":
        from app.ops.cli import main as ops_main

        return ops_main(sys.argv[2:])
    if sys.argv[1:] == ["--self-check"]:
        return _self_check()
    print("Usage: SmartTrack.Backend.exe ops --instance-root <folder> <command> ... | --self-check", file=sys.stderr)
    return 2


if __name__ == "__main__":
    raise SystemExit(main())
