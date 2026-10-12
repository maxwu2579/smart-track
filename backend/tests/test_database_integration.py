"""Integration tests against a real, isolated PostgreSQL test database.

Skipped unless STV2_TEST_DATABASE_URL is set. (The name deliberately does not
start with SMARTTRACK_: it is test tooling, not a backend setting.) See the
README for how to set it without typing the password on screen.

Before anything is created or dropped, the target is checked twice
(tests/database_support.py); a failed check stops every test in this module:

- from the configuration: SMARTTRACK_ENVIRONMENT must be `test`; the host must
  be the local machine; the database name must end with `_test` and must not
  look like a development or production database; the role must not be an
  administrator; and the target must not be the database the application itself
  is configured to use;
- from the server: the connected database is the one named, and the role is not
  a superuser.

The tests work inside a schema they create and drop, except the migration test,
which applies and removes the (empty) baseline in the default schema and refuses
to start if migration history is already present there. Synthetic data only.
"""

import uuid
from collections.abc import Callable, Iterator

import pytest
from alembic import command
from fastapi import FastAPI
from fastapi.testclient import TestClient
from sqlalchemy import text
from sqlalchemy.exc import IntegrityError
from sqlalchemy.orm import Session

from app.config import Settings
from app.infrastructure.database import (
    Database,
    DatabaseCommitOutcomeUnknownError,
    DatabaseTransactionError,
    DatabaseUnavailableError,
    parse_database_url,
)
from tests.database_support import (
    APPLICATION_DATABASE_URLS,
    DB_PASSWORD,
    PROCESS_ENVIRONMENT,
    TEST_DATABASE_URL,
    UnsafeTestDatabaseError,
    check_connected_target,
    check_integration_target,
    full_exception_text,
)
from tests.test_migrations import alembic_config

pytestmark = pytest.mark.skipif(
    not TEST_DATABASE_URL,
    reason="PostgreSQL integration not verified: STV2_TEST_DATABASE_URL is not set",
)


@pytest.fixture(scope="module")
def database() -> Iterator[Database]:
    assert TEST_DATABASE_URL is not None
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


@pytest.fixture
def table(database: Database) -> Iterator[str]:
    """A throw-away table in a throw-away schema; returns its qualified name."""
    schema = f"stv2_it_{uuid.uuid4().hex[:12]}"
    name = f"{schema}.item"
    with database.transaction() as session:
        session.execute(text(f"CREATE SCHEMA {schema}"))
        session.execute(
            text(
                f"CREATE TABLE {name} ("
                " id integer PRIMARY KEY,"
                " code text NOT NULL,"
                " CONSTRAINT uq_item_code UNIQUE (code) DEFERRABLE INITIALLY DEFERRED)"
            )
        )
    yield name
    with database.transaction() as session:
        session.execute(text(f"DROP SCHEMA {schema} CASCADE"))


def _codes(database: Database, table: str) -> list[str]:
    with database.session() as session:
        return list(session.execute(text(f"SELECT code FROM {table} ORDER BY id")).scalars())


def _insert(session: Session, table: str, item_id: int, code: str) -> None:
    session.execute(
        text(f"INSERT INTO {table} (id, code) VALUES (:id, :code)"), {"id": item_id, "code": code}
    )


def test_connection_check_succeeds(database: Database) -> None:
    database.check_connection()

    assert database.engine.pool.checkedout() == 0


def test_server_is_postgresql_reached_through_psycopg_3(database: Database) -> None:
    with database.session() as session:
        version = session.execute(text("SELECT version()")).scalar_one()

    assert version.startswith("PostgreSQL")
    assert database.engine.dialect.driver == "psycopg"


def test_committed_work_is_visible_to_a_new_session(database: Database, table: str) -> None:
    with database.transaction() as session:
        _insert(session, table, 1, "SYN-A")
        _insert(session, table, 2, "SYN-B")

    assert _codes(database, table) == ["SYN-A", "SYN-B"]
    assert database.engine.pool.checkedout() == 0


def test_exception_in_the_block_rolls_everything_back(database: Database, table: str) -> None:
    with pytest.raises(KeyError):
        with database.transaction() as session:
            _insert(session, table, 1, "SYN-A")
            raise KeyError("synthetic")

    assert _codes(database, table) == []
    assert database.engine.pool.checkedout() == 0


def test_session_without_commit_saves_nothing(database: Database, table: str) -> None:
    with database.session() as session:
        _insert(session, table, 1, "SYN-A")

    assert _codes(database, table) == []


def test_statement_error_reaches_the_caller_and_nothing_is_saved(
    database: Database, table: str
) -> None:
    with pytest.raises(IntegrityError) as excinfo:
        with database.transaction() as session:
            _insert(session, table, 1, "SYN-A")
            _insert(session, table, 1, "SYN-SECRET-VALUE")

    # hide_parameters keeps bound values out of the error text.
    assert "SYN-SECRET-VALUE" not in str(excinfo.value)
    assert _codes(database, table) == []
    assert database.engine.pool.checkedout() == 0


def test_commit_rejected_by_the_server_is_a_known_failure_and_nothing_is_saved(
    database: Database, table: str
) -> None:
    reached_after_block = False

    # The unique constraint is deferred, so the violation surfaces at COMMIT,
    # and the server answers it: the outcome is known.
    with pytest.raises(DatabaseTransactionError):
        with database.transaction() as session:
            _insert(session, table, 1, "SYN-A")
            _insert(session, table, 2, "SYN-A")
        reached_after_block = True

    assert not reached_after_block
    assert _codes(database, table) == []
    assert database.engine.pool.checkedout() == 0


def test_database_is_usable_again_after_a_failed_transaction(
    database: Database, table: str
) -> None:
    with pytest.raises(DatabaseTransactionError):
        with database.transaction() as session:
            _insert(session, table, 1, "SYN-A")
            _insert(session, table, 2, "SYN-A")

    with database.transaction() as session:
        _insert(session, table, 3, "SYN-C")

    assert _codes(database, table) == ["SYN-C"]


def test_connection_lost_at_commit_is_an_unknown_outcome(database: Database, table: str) -> None:
    reached_after_block = False

    with pytest.raises(DatabaseCommitOutcomeUnknownError) as excinfo:
        with database.transaction() as session:
            _insert(session, table, 1, "SYN-A")
            backend_pid = session.execute(text("SELECT pg_backend_pid()")).scalar_one()
            # A second connection ends this transaction's server process, so the
            # COMMIT that follows is sent on a dead connection.
            with database.session() as other:
                assert other.execute(
                    text("SELECT pg_terminate_backend(:pid)"), {"pid": backend_pid}
                ).scalar_one()
        reached_after_block = True

    assert not reached_after_block
    assert "may or may not" in str(excinfo.value)
    # The caller cannot tell from the error; only the database can say. Here the
    # server process died before COMMIT, so reconciliation finds nothing.
    assert _codes(database, table) == []
    # The broken connection was discarded and the pool still works.
    assert database.engine.pool.checkedout() == 0
    with database.transaction() as session:
        _insert(session, table, 2, "SYN-B")
    assert _codes(database, table) == ["SYN-B"]


def test_connection_lost_inside_the_block_is_unavailable_and_nothing_is_saved(
    database: Database, table: str
) -> None:
    with pytest.raises(DatabaseUnavailableError):
        with database.transaction() as session:
            _insert(session, table, 1, "SYN-A")
            backend_pid = session.execute(text("SELECT pg_backend_pid()")).scalar_one()
            with database.session() as other:
                other.execute(text("SELECT pg_terminate_backend(:pid)"), {"pid": backend_pid})
            # Fails before any COMMIT is sent: a known outcome.
            _insert(session, table, 2, "SYN-B")

    assert _codes(database, table) == []
    assert database.engine.pool.checkedout() == 0


def test_wrong_password_is_unavailable_and_the_password_is_not_reported(
    database: Database,
) -> None:
    assert TEST_DATABASE_URL is not None
    wrong = parse_database_url(TEST_DATABASE_URL).set(password=DB_PASSWORD)
    other = Database(wrong.render_as_string(hide_password=False))
    try:
        with pytest.raises(DatabaseUnavailableError) as excinfo:
            other.check_connection()
    finally:
        other.dispose()

    assert DB_PASSWORD not in full_exception_text(excinfo.value)


def test_missing_database_is_unavailable(database: Database) -> None:
    assert TEST_DATABASE_URL is not None
    missing = parse_database_url(TEST_DATABASE_URL).set(
        database=f"stv2_missing_{uuid.uuid4().hex[:8]}_test"
    )
    other = Database(missing.render_as_string(hide_password=False))
    try:
        with pytest.raises(DatabaseUnavailableError):
            other.check_connection()
    finally:
        other.dispose()


def test_dispose_closes_pooled_connections(database: Database) -> None:
    assert TEST_DATABASE_URL is not None
    own = Database(TEST_DATABASE_URL)
    own.check_connection()
    assert own.engine.pool.checkedin() == 1

    own.dispose()

    assert own.engine.pool.checkedin() == 0
    assert own.engine.pool.checkedout() == 0


def test_readiness_is_200_when_postgresql_answers(
    database: Database, make_app: Callable[..., FastAPI]
) -> None:
    with TestClient(make_app(database_url=TEST_DATABASE_URL)) as client:
        response = client.get("/api/v1/health/ready")

    assert response.status_code == 200
    assert response.json() == {"status": "ready"}


def test_baseline_migration_applies_and_reverts(database: Database) -> None:
    settings = Settings(_env_file=None, environment="test", database_url=TEST_DATABASE_URL)

    def default_schema_tables() -> set[str]:
        with database.session() as session:
            return set(
                session.execute(
                    text("SELECT tablename FROM pg_tables WHERE schemaname = current_schema()")
                ).scalars()
            )

    before = default_schema_tables()
    if "alembic_version" in before:
        pytest.fail(
            "Refusing to run: the test database already holds migration history"
            " (an alembic_version table). It is not a clean test database.",
            pytrace=False,
        )

    try:
        command.upgrade(alembic_config(settings), "head")
        with database.session() as session:
            applied = list(
                session.execute(text("SELECT version_num FROM alembic_version")).scalars()
            )
        assert applied == ["0001"]
        # The baseline adds nothing but Alembic's bookkeeping table.
        assert default_schema_tables() - before == {"alembic_version"}

        command.downgrade(alembic_config(settings), "base")
        with database.session() as session:
            remaining = list(
                session.execute(text("SELECT version_num FROM alembic_version")).scalars()
            )
        assert remaining == []
    finally:
        # Leaves the test database as it was found.
        with database.transaction() as session:
            session.execute(text("DROP TABLE IF EXISTS alembic_version"))

    assert default_schema_tables() == before
