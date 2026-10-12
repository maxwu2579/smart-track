import os
from collections.abc import Callable, Iterator

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient
from pydantic import BaseModel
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

# Synthetic values that must never reach an HTTP response or a log line.
SECRET_IN_EXCEPTION = "SYNTHETIC_EXC_SECRET_7f3a"
SECRET_IN_CAUSE = "SYNTHETIC_CAUSE_SECRET_91bc"
SECRET_IN_BODY = "SYNTHETIC_BODY_PASSWORD_55de"
SECRET_IN_HEADER = "SYNTHETIC_BEARER_TOKEN_c0ffee"


def loopback_client(app: FastAPI) -> TestClient:
    """An in-memory client whose connection looks like a local one.

    The plain TestClient reports a peer called "testclient" and a server called
    "testserver": not a loopback connection, so the unauthenticated
    configuration endpoints refuse it. No socket is opened either way.
    """
    return TestClient(app, base_url="http://127.0.0.1:8000", client=("127.0.0.1", 50000))


class _Login(BaseModel):
    username: str
    password: str


@pytest.fixture(autouse=True)
def _isolated_environment(monkeypatch: pytest.MonkeyPatch) -> None:
    """Tests never read the developer's real SMARTTRACK_* variables."""
    for name in list(os.environ):
        if name.upper().startswith("SMARTTRACK_"):
            monkeypatch.delenv(name)


def _add_synthetic_routes(app: FastAPI) -> None:
    """Routes that exist only to exercise the error handling paths."""

    @app.get("/api/v1/_test/boom")
    async def boom() -> None:
        try:
            raise ValueError(f"postgresql://synthetic_user:{SECRET_IN_CAUSE}@db.invalid/synthetic")
        except ValueError as cause:
            raise RuntimeError(f"login failed, password={SECRET_IN_EXCEPTION}") from cause

    @app.post("/api/v1/_test/boom-with-body")
    async def boom_with_body(login: _Login) -> None:
        raise RuntimeError(f"could not process credentials for {login.username}: {login.password}")

    @app.get("/api/v1/_test/items/{item_id}")
    async def get_item(item_id: int) -> dict[str, int]:
        return {"item_id": item_id}


@pytest.fixture
def make_app() -> Callable[..., FastAPI]:
    def _make(**settings: object) -> FastAPI:
        settings.setdefault("environment", "test")
        app = create_app(Settings(_env_file=None, **settings))
        _add_synthetic_routes(app)
        return app

    return _make


@pytest.fixture
def app(make_app: Callable[..., FastAPI]) -> FastAPI:
    return make_app()


@pytest.fixture
def client(app: FastAPI) -> Iterator[TestClient]:
    with TestClient(app) as test_client:
        yield test_client


@pytest.fixture(scope="module")
def integration_database() -> Iterator[Database]:
    """The guarded PostgreSQL test database, for integration tests only.

    Every integration test must reach the database through this fixture: it
    checks the target twice (configuration, then the server itself; see
    tests/database_support.py) and stops the test before anything is created,
    changed or dropped if either check fails.
    """
    assert TEST_DATABASE_URL is not None, "integration modules are skipped without the test URL"
    try:
        target = check_integration_target(
            TEST_DATABASE_URL,
            environment=PROCESS_ENVIRONMENT,
            application_urls=APPLICATION_DATABASE_URLS,
        )
    except UnsafeTestDatabaseError as exc:
        pytest.fail(f"Refusing to run PostgreSQL integration tests: {exc}.", pytrace=False)

    db = Database(TEST_DATABASE_URL)
    try:
        check_connected_target(db, target)
    except UnsafeTestDatabaseError as exc:
        db.dispose()
        pytest.fail(f"Refusing to run PostgreSQL integration tests: {exc}.", pytrace=False)
    except DatabaseUnavailableError:
        db.dispose()
        pytest.fail(
            "The PostgreSQL test database could not be reached with the configured role.",
            pytrace=False,
        )
    yield db
    db.dispose()


def default_schema_tables(database: Database) -> set[str]:
    with database.session() as session:
        return set(
            session.execute(
                text("SELECT tablename FROM pg_tables WHERE schemaname = current_schema()")
            ).scalars()
        )


@pytest.fixture(scope="module")
def migrated_database(integration_database: Database) -> Iterator[Database]:
    """The guarded test database with every migration applied, for one test module.

    Refuses to start if migration history or application tables are already
    there, and removes everything it created at the end.
    """
    from alembic import command

    from tests.test_migrations import alembic_config

    database = integration_database
    before = default_schema_tables(database)
    if before & ({"alembic_version"} | set(APPLICATION_TABLES)):
        pytest.fail(
            "Refusing to run: the test database already holds migration history or"
            " application tables. It is not a clean test database.",
            pytrace=False,
        )
    settings = Settings(_env_file=None, environment="test", database_url=TEST_DATABASE_URL)
    try:
        command.upgrade(alembic_config(settings), "head")
        yield database
    finally:
        with database.transaction() as session:
            session.execute(
                text(f"DROP TABLE IF EXISTS {', '.join(APPLICATION_TABLES)}, alembic_version")
            )
    assert default_schema_tables(database) == before


@pytest.fixture
def clean_database(migrated_database: Database) -> Iterator[Database]:
    """The migrated test database; every application table is emptied after the test."""
    yield migrated_database
    with migrated_database.transaction() as session:
        session.execute(text(f"TRUNCATE {', '.join(APPLICATION_TABLES)}"))
