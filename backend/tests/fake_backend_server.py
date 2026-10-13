"""Runs the real backend on a loopback port against the guarded test database.

For the C# client's cross-process integration tests (tests/SmartTrack.ClientCore.Tests,
`BackendProcess`). Not a pytest module and not a way to run the backend: it
refuses anything but the dedicated test database.

    python -m tests.fake_backend_server        (from `backend`)

Needs what the PostgreSQL integration tests need: STV2_TEST_DATABASE_URL and
SMARTTRACK_ENVIRONMENT=test. The target is checked twice with the same guard as
the pytest fixtures (tests/database_support.py) before anything is created, the
database must be clean, and everything created is dropped at the end.

The server listens on 127.0.0.1 only, on a port chosen by the system, with the
internal Fake endpoints mounted. It is controlled over stdin and answers on
stdout, one line each; logs go to stderr:

    READY <port>          printed once the server accepts connections
    counts  -> COUNTS {"table": rows, ...}
    reset   -> RESET       every application table emptied
    stop    -> STOPPED     (also on end of input, so a dead parent cleans up)
    REFUSED <reason>      printed instead of READY; exit code 3
"""

import json
import socket
import sys
import threading
import time

import uvicorn
from alembic import command
from sqlalchemy import text

from app.config import Settings
from app.infrastructure.database import Database, DatabaseUnavailableError
from app.main import create_app
from tests.database_support import (
    APPLICATION_DATABASE_URLS,
    APPLICATION_TABLES,
    PROCESS_ENVIRONMENT,
    TEST_DATABASE_URL,
    UnsafeTestDatabaseError,
    check_connected_target,
    check_integration_target,
)
from tests.test_migrations import alembic_config

_STARTUP_SECONDS = 30


def _say(line: str) -> None:
    print(line, flush=True)


def _tables(database: Database) -> set[str]:
    with database.session() as session:
        return set(
            session.execute(
                text("SELECT tablename FROM pg_tables WHERE schemaname = current_schema()")
            ).scalars()
        )


def _guarded_database() -> Database:
    """The test database, checked like `integration_database` in tests/conftest.py."""
    if not TEST_DATABASE_URL:
        raise UnsafeTestDatabaseError("STV2_TEST_DATABASE_URL is not set")
    target = check_integration_target(
        TEST_DATABASE_URL,
        environment=PROCESS_ENVIRONMENT,
        application_urls=APPLICATION_DATABASE_URLS,
    )
    database = Database(TEST_DATABASE_URL)
    try:
        check_connected_target(database, target)
        if _tables(database) & ({"alembic_version"} | set(APPLICATION_TABLES)):
            raise UnsafeTestDatabaseError(
                "the test database already holds migration history or application tables"
            )
    except BaseException:
        database.dispose()
        raise
    return database


def main() -> int:
    try:
        database = _guarded_database()
    except UnsafeTestDatabaseError as exc:
        _say(f"REFUSED {exc}")
        return 3
    except DatabaseUnavailableError:
        _say("REFUSED the test database could not be reached with the configured role")
        return 3

    before = _tables(database)
    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    listener.bind(("127.0.0.1", 0))
    port = listener.getsockname()[1]
    settings = Settings(
        _env_file=None,
        environment="test",
        host="127.0.0.1",
        port=port,
        database_url=TEST_DATABASE_URL,
        internal_fake_scan_enabled=True,
    )
    server: uvicorn.Server | None = None
    thread: threading.Thread | None = None
    try:
        command.upgrade(alembic_config(settings), "head")
        # The same options as app.main: forwarding headers never rewrite the peer.
        server = uvicorn.Server(
            uvicorn.Config(
                create_app(settings), log_config=None, access_log=False, proxy_headers=False
            )
        )
        thread = threading.Thread(target=server.run, kwargs={"sockets": [listener]}, daemon=True)
        thread.start()
        deadline = time.monotonic() + _STARTUP_SECONDS
        while not server.started:
            if not thread.is_alive() or time.monotonic() > deadline:
                _say("REFUSED the backend did not start")
                return 3
            time.sleep(0.05)
        _say(f"READY {port}")

        for line in sys.stdin:
            request = line.strip()
            if request == "stop":
                break
            if request == "counts":
                with database.session() as session:
                    counts = {
                        table: session.execute(text(f"SELECT count(*) FROM {table}")).scalar_one()
                        for table in APPLICATION_TABLES
                    }
                _say(f"COUNTS {json.dumps(counts)}")
            elif request == "reset":
                with database.transaction() as session:
                    session.execute(text(f"TRUNCATE {', '.join(APPLICATION_TABLES)}"))
                _say("RESET")
    finally:
        if server is not None and thread is not None:
            server.should_exit = True
            thread.join(timeout=15)
        listener.close()
        with database.transaction() as session:
            session.execute(
                text(f"DROP TABLE IF EXISTS {', '.join(APPLICATION_TABLES)}, alembic_version")
            )
        clean = _tables(database) == before
        database.dispose()
        _say("STOPPED" if clean else "STOPPED with objects left behind")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
