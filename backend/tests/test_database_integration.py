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
which applies and removes every revision in the default schema and refuses to
start if migration history or application tables are already present there. Synthetic data only.
"""

import uuid
from collections.abc import Callable, Iterator

import pytest
from alembic import command
from alembic.autogenerate import compare_metadata
from alembic.migration import MigrationContext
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
from app.infrastructure import models  # noqa: F401  (registers the tables on Base.metadata)
from app.infrastructure.orm_base import Base
from tests.database_support import (
    APPLICATION_TABLES,
    DB_PASSWORD,
    TEST_DATABASE_URL,
    full_exception_text,
)
from tests.test_migrations import alembic_config

pytestmark = pytest.mark.skipif(
    not TEST_DATABASE_URL,
    reason="PostgreSQL integration not verified: STV2_TEST_DATABASE_URL is not set",
)


@pytest.fixture(scope="module")
def database(integration_database: Database) -> Database:
    # The guard lives in conftest.py, shared with the other integration modules.
    return integration_database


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


TABLES_1_1B = {"factories", "products", "barcode_profile_versions"}
TABLES_1_1C = {"batches", "batch_products"}
TABLES_1_1D = {"event_receipts", "global_barcodes"}
TABLES_1_1E = {"scan_decisions", "reject_requests", "scan_history", "history_setting_changes"}
TABLES_1_1G_M1 = {"batch_field_catalog"}
TABLES_1_1G_M2 = {"custom_fields", "custom_field_versions"}
ALL_TABLES = TABLES_1_1B | TABLES_1_1C | TABLES_1_1D | TABLES_1_1E | TABLES_1_1G_M1 | TABLES_1_1G_M2
# Revision 0009 (stations). ALL_TABLES keeps meaning "every table up to 0008".
TABLES_0009 = {"stations", "station_credentials"}
# Revisions 0010-0014 (export templates, accounts and audit, operator recording, license).
TABLES_0014 = {"export_templates", "user_accounts", "user_sessions", "audit_events", "license_keys", "license_state"}
# Revisions 0015-0017 (SAP -> DN mappings and import settings; 0016 adds columns only; the automatic export).
TABLES_0015 = {"factory_role_features", "sap_mappings", "sap_import_settings", "sap_export_settings", "sap_export_requests",
               "sap_export_files", "sap_exported_scans"}


def test_migrations_apply_and_revert(database: Database) -> None:
    settings = Settings(_env_file=None, environment="test", database_url=TEST_DATABASE_URL)

    def default_schema_tables() -> set[str]:
        with database.session() as session:
            return set(
                session.execute(
                    text("SELECT tablename FROM pg_tables WHERE schemaname = current_schema()")
                ).scalars()
            )

    def applied_revisions() -> list[str]:
        with database.session() as session:
            return list(session.execute(text("SELECT version_num FROM alembic_version")).scalars())

    before = default_schema_tables()
    if before & ({"alembic_version"} | ALL_TABLES | TABLES_0009 | TABLES_0014 | TABLES_0015):
        pytest.fail(
            "Refusing to run: the test database already holds migration history or"
            " application tables. It is not a clean test database.",
            pytrace=False,
        )

    try:
        command.upgrade(alembic_config(settings), "head")
        assert applied_revisions() == ["0021"]
        assert default_schema_tables() - before == {"alembic_version"} | ALL_TABLES | TABLES_0009 | TABLES_0014 | TABLES_0015

        # The models and the migration describe the same schema.
        with database.engine.connect() as connection:
            differences = compare_metadata(MigrationContext.configure(connection), Base.metadata)
        assert differences == []

        def history_indexes() -> set[str]:
            with database.engine.connect() as connection:
                return set(
                    connection.execute(
                        text(
                            "SELECT indexname FROM pg_indexes WHERE schemaname = current_schema()"
                            " AND indexname IN ('ix_event_receipts_created_at',"
                            " 'ix_event_receipts_batch_id_created_at', 'ix_event_receipts_product_id_created_at',"
                            " 'ix_scan_history_barcode')"
                        )
                    ).scalars()
                )

        assert len(history_indexes()) == 4

        # Back to 0014: only the SAP tables are gone.
        command.downgrade(alembic_config(settings), "0014")
        assert applied_revisions() == ["0014"]
        assert default_schema_tables() - before == {"alembic_version"} | ALL_TABLES | TABLES_0009 | TABLES_0014

        # Back to 0009: the tables of 0010-0014 are gone, the station tables remain.
        command.downgrade(alembic_config(settings), "0009")
        assert applied_revisions() == ["0009"]
        assert default_schema_tables() - before == {"alembic_version"} | ALL_TABLES | TABLES_0009

        # One step back: the station tables and event_receipts.station_id are gone (0009).
        command.downgrade(alembic_config(settings), "0008")
        assert applied_revisions() == ["0008"]
        assert default_schema_tables() - before == {"alembic_version"} | ALL_TABLES
        with database.session() as session:
            assert "station_id" not in set(
                session.execute(
                    text(
                        "SELECT column_name FROM information_schema.columns"
                        " WHERE table_schema = current_schema() AND table_name = 'event_receipts'"
                    )
                ).scalars()
            )

        # One step back: only the History query indexes are gone (1.1G-M3-1); every table stays.
        command.downgrade(alembic_config(settings), "0007")
        assert applied_revisions() == ["0007"]
        assert history_indexes() == set()
        assert default_schema_tables() - before == {"alembic_version"} | ALL_TABLES

        # One step back: the fixed-field tables and the snapshot column are gone (1.1G-M2).
        command.downgrade(alembic_config(settings), "0006")
        assert applied_revisions() == ["0006"]
        assert default_schema_tables() - before == {"alembic_version"} | (ALL_TABLES - TABLES_1_1G_M2)
        with database.engine.connect() as connection:
            snapshot_column = connection.execute(
                text(
                    "SELECT count(*) FROM information_schema.columns WHERE table_schema = current_schema()"
                    " AND table_name = 'scan_history' AND column_name = 'fixed_fields'"
                )
            ).scalar_one()
        assert snapshot_column == 0

        # Another step back: the catalogue and the two traceability columns are gone (1.1G-M1).
        command.downgrade(alembic_config(settings), "0005")
        assert applied_revisions() == ["0005"]
        assert default_schema_tables() - before == (
            {"alembic_version"} | TABLES_1_1B | TABLES_1_1C | TABLES_1_1D | TABLES_1_1E
        )
        with database.engine.connect() as connection:
            history_columns = set(
                connection.execute(
                    text(
                        "SELECT column_name FROM information_schema.columns"
                        " WHERE table_schema = current_schema() AND table_name = 'scan_history'"
                    )
                ).scalars()
            )
        assert history_columns == {
            "source_event_id", "barcode", "camera_score", "camera_count", "captured_at", "created_at"
        }

        # Another step back: the scan slice tables are gone; keys and receipts remain.
        command.downgrade(alembic_config(settings), "0004")
        assert applied_revisions() == ["0004"]
        assert default_schema_tables() - before == (
            {"alembic_version"} | TABLES_1_1B | TABLES_1_1C | TABLES_1_1D
        )

        # A second step back: the Barcode store and the receipts are gone too.
        command.downgrade(alembic_config(settings), "0003")
        assert applied_revisions() == ["0003"]
        assert default_schema_tables() - before == (
            {"alembic_version"} | TABLES_1_1B | TABLES_1_1C
        )

        # A third step back: the Batch tables are gone, the 1.1B tables remain.
        command.downgrade(alembic_config(settings), "0002")
        assert applied_revisions() == ["0002"]
        assert default_schema_tables() - before == {"alembic_version"} | TABLES_1_1B
        with database.engine.connect() as connection:
            constraints = set(
                connection.execute(
                    text(
                        "SELECT conname FROM pg_constraint"
                        " WHERE conrelid = 'products'::regclass AND contype = 'u'"
                    )
                ).scalars()
            )
        # The constraint added for the association is removed again.
        assert constraints == {"uq_products_factory_id_code"}

        # A fourth step back: the 1.1B tables are gone, the baseline remains.
        command.downgrade(alembic_config(settings), "0001")
        assert applied_revisions() == ["0001"]
        assert default_schema_tables() - before == {"alembic_version"}

        # And forward again, from the baseline.
        command.upgrade(alembic_config(settings), "head")
        assert default_schema_tables() - before == {"alembic_version"} | ALL_TABLES | TABLES_0009 | TABLES_0014 | TABLES_0015

        command.downgrade(alembic_config(settings), "base")
        assert applied_revisions() == []
        assert default_schema_tables() - before == {"alembic_version"}
    finally:
        # Leaves the test database as it was found.
        with database.transaction() as session:
            session.execute(
                text(f"DROP TABLE IF EXISTS {', '.join(APPLICATION_TABLES)}, alembic_version")
            )

    assert default_schema_tables() == before
