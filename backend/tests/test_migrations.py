"""Alembic setup, checked without a PostgreSQL server.

Applying migrations to a real database is covered by test_database_integration.py.
"""

import io
from pathlib import Path

import pytest
from alembic import command
from alembic.config import Config
from alembic.script import ScriptDirectory
from alembic.util import CommandError

from app.config import Settings
from app.infrastructure import models  # noqa: F401  (registers the tables on Base.metadata)
from app.infrastructure.orm_base import Base
from tests.database_support import DB_PASSWORD, full_exception_text, unreachable_database_url

BACKEND_DIR = Path(__file__).resolve().parents[1]
ALEMBIC_INI = BACKEND_DIR / "alembic.ini"


def alembic_config(settings: Settings | None = None) -> Config:
    config = Config(str(ALEMBIC_INI), output_buffer=io.StringIO(), stdout=io.StringIO())
    if settings is not None:
        config.attributes["settings"] = settings
    return config


def test_alembic_ini_holds_no_connection_url() -> None:
    config = alembic_config()

    assert config.get_main_option("sqlalchemy.url") is None
    content = ALEMBIC_INI.read_text(encoding="utf-8")
    assert "://" not in content
    assert "password" not in content.lower()


def test_history_is_a_single_line_starting_at_the_baseline() -> None:
    scripts = ScriptDirectory.from_config(alembic_config())

    assert scripts.get_heads() == ["0005"]
    assert scripts.get_bases() == ["0001"]
    assert scripts.get_revision("0001").down_revision is None
    assert scripts.get_revision("0002").down_revision == "0001"
    assert scripts.get_revision("0003").down_revision == "0002"
    assert scripts.get_revision("0004").down_revision == "0003"
    assert scripts.get_revision("0005").down_revision == "0004"


def test_only_the_reviewed_tables_are_defined() -> None:
    # Factory, Product and profile versions (1.1B); Batch and its Product
    # association (1.1C); the global Barcode store and the event receipts
    # (1.1D); scan decisions, Reject Requests, Scan History and the History
    # setting log (1.1E). No BarcodeRecord, device or export table.
    assert set(Base.metadata.tables) == {
        "factories",
        "products",
        "barcode_profile_versions",
        "batches",
        "batch_products",
        "event_receipts",
        "global_barcodes",
        "scan_decisions",
        "reject_requests",
        "scan_history",
        "history_setting_changes",
    }


def test_batch_tables_hold_no_lifecycle_duplicate_or_profile_columns() -> None:
    # Undecided or out-of-scope behaviour is not modelled: no Batch status, no
    # Barcode or Duplicate key per Batch, no profile version on the association.
    assert set(Base.metadata.tables["batches"].columns.keys()) == {
        "id",
        "factory_id",
        "code",
        "created_at",
    }
    assert set(Base.metadata.tables["batch_products"].columns.keys()) == {
        "batch_id",
        "product_id",
        "factory_id",
        "created_at",
    }


def test_offline_upgrade_generates_sql_without_any_database() -> None:
    config = alembic_config()

    command.upgrade(config, "head", sql=True)

    sql = config.output_buffer.getvalue()
    assert "CREATE TABLE alembic_version" in sql
    assert "INSERT INTO alembic_version (version_num) VALUES ('0001')" in sql
    for table in (
        "factories",
        "products",
        "barcode_profile_versions",
        "batches",
        "batch_products",
        "event_receipts",
        "global_barcodes",
        "scan_decisions",
        "reject_requests",
        "scan_history",
        "history_setting_changes",
    ):
        assert f"CREATE TABLE {table} (" in sql
    # Alembic's bookkeeping table and the eleven application tables; nothing else.
    assert sql.count("CREATE TABLE") == 12
    assert "DROP " not in sql


def test_profile_limits_are_required_and_have_no_default_in_the_schema() -> None:
    config = alembic_config()

    command.upgrade(config, "head", sql=True)

    sql = config.output_buffer.getvalue()
    assert "min_camera_score NUMERIC NOT NULL" in sql
    assert "expected_camera_count INTEGER NOT NULL" in sql
    # The only column defaults are the creation and change timestamps. No
    # result, reason, state or History value is ever defaulted by the schema.
    assert sql.count(" DEFAULT ") == 11
    assert sql.count("created_at TIMESTAMP WITH TIME ZONE DEFAULT now() NOT NULL") == 10
    assert sql.count("changed_at TIMESTAMP WITH TIME ZONE DEFAULT now() NOT NULL") == 1


def test_offline_downgrade_drops_only_the_1_1b_tables() -> None:
    config = alembic_config()

    command.downgrade(config, "0002:0001", sql=True)

    sql = config.output_buffer.getvalue()
    assert sql.count("DROP TABLE") == 3
    for table in ("barcode_profile_versions", "products", "factories"):
        assert f"DROP TABLE {table};" in sql


def test_offline_downgrade_of_the_batch_revision_touches_nothing_else() -> None:
    config = alembic_config()

    command.downgrade(config, "0003:0002", sql=True)

    sql = config.output_buffer.getvalue()
    assert sql.count("DROP TABLE") == 2
    for table in ("batch_products", "batches"):
        assert f"DROP TABLE {table};" in sql
    assert "ALTER TABLE products DROP CONSTRAINT uq_products_id_factory_id;" in sql
    for kept in ("factories", "barcode_profile_versions"):
        assert kept not in sql


def test_barcode_store_schema_is_global_exact_and_minimal() -> None:
    config = alembic_config()

    command.upgrade(config, "0003:0004", sql=True)

    sql = config.output_buffer.getvalue()
    # The key is the Barcode alone, compared byte for byte, 1 to 256 code points.
    assert 'barcode TEXT COLLATE "C" NOT NULL' in sql
    assert "CONSTRAINT pk_global_barcodes PRIMARY KEY (barcode)" in sql
    assert "CHECK (char_length(barcode) BETWEEN 1 AND 256)" in sql
    # Code-point counting needs UTF-8; the revision refuses any other encoding.
    assert "current_setting('server_encoding') <> 'UTF8'" in sql
    assert "CONSTRAINT pk_event_receipts PRIMARY KEY (source_event_id)" in sql
    # No existing table is altered, and nothing is dropped.
    assert "ALTER TABLE" not in sql
    assert "DROP " not in sql

    # No scope, lifecycle, expiry or scan-content column in either store.
    assert set(Base.metadata.tables["global_barcodes"].columns.keys()) == {
        "barcode",
        "first_source_event_id",
        "created_at",
    }
    assert set(Base.metadata.tables["event_receipts"].columns.keys()) == {
        "source_event_id",
        "fingerprint_version",
        "fingerprint",
        "product_id",
        "profile_version_id",
        "batch_id",
        "barcode_claim",
        "created_at",
    }


def test_offline_downgrade_of_the_barcode_revision_touches_nothing_else() -> None:
    config = alembic_config()

    command.downgrade(config, "0004:0003", sql=True)

    sql = config.output_buffer.getvalue()
    assert sql.count("DROP TABLE") == 2
    for table in ("global_barcodes", "event_receipts"):
        assert f"DROP TABLE {table};" in sql
    assert "ALTER TABLE" not in sql
    for kept in ("factories", "products", "barcode_profile_versions", "batches"):
        assert kept not in sql


def test_scan_slice_revision_adds_four_tables_and_alters_nothing() -> None:
    config = alembic_config()

    command.upgrade(config, "0004:0005", sql=True)

    sql = config.output_buffer.getvalue()
    assert sql.count("CREATE TABLE") == 4
    # The Phase 1.1D stores are exactly as revision 0004 left them.
    assert "ALTER TABLE" not in sql
    assert "DROP " not in sql
    assert "INSERT INTO history_setting_changes" not in sql
    # No search structure over operational records, and none yet over History.
    assert "CREATE INDEX" not in sql
    assert "CREATE UNIQUE INDEX" not in sql
    assert sql.count('barcode TEXT COLLATE "C" NOT NULL') == 2
    assert "(result = 'RED') = (is_duplicate OR is_low_score OR is_count_too_short)" in sql

    # No expiry, device, timing or scan-content column where it does not belong.
    assert set(Base.metadata.tables["scan_decisions"].columns.keys()) == {
        "source_event_id",
        "result",
        "is_duplicate",
        "is_low_score",
        "is_count_too_short",
        "history_recorded",
        "created_at",
    }
    assert set(Base.metadata.tables["reject_requests"].columns.keys()) == {
        "source_event_id",
        "barcode",
        "state",
        "dispatch_attempt_id",
        "dispatch_started_at",
        "dispatch_result_at",
        "created_at",
    }
    assert set(Base.metadata.tables["scan_history"].columns.keys()) == {
        "source_event_id",
        "barcode",
        "camera_score",
        "camera_count",
        "captured_at",
        "created_at",
    }
    assert set(Base.metadata.tables["history_setting_changes"].columns.keys()) == {
        "id",
        "enabled",
        "changed_at",
    }
    # The 1.1D tables did not gain a column.
    assert len(Base.metadata.tables["event_receipts"].columns) == 8
    assert len(Base.metadata.tables["global_barcodes"].columns) == 3


def test_offline_downgrade_of_the_scan_slice_revision_keeps_keys_and_receipts() -> None:
    config = alembic_config()

    command.downgrade(config, "0005:0004", sql=True)

    sql = config.output_buffer.getvalue()
    assert sql.count("DROP TABLE") == 4
    for table in ("history_setting_changes", "scan_history", "reject_requests", "scan_decisions"):
        assert f"DROP TABLE {table};" in sql
    assert "ALTER TABLE" not in sql
    for kept in ("global_barcodes", "event_receipts", "batches", "products"):
        assert kept not in sql


def test_online_upgrade_refuses_to_run_without_a_database_url() -> None:
    settings = Settings(_env_file=None, environment="test")

    with pytest.raises(CommandError, match="The database is not configured"):
        command.upgrade(alembic_config(settings), "head")


def test_online_upgrade_fails_clearly_when_postgresql_is_unreachable() -> None:
    settings = Settings(_env_file=None, environment="test", database_url=unreachable_database_url())

    with pytest.raises(CommandError) as excinfo:
        command.upgrade(alembic_config(settings), "head")

    assert str(excinfo.value) == "The database is unavailable."
    # Nothing is chained: the driver's text (host, port, user) is not printed either.
    assert excinfo.value.__cause__ is None
    assert excinfo.value.__suppress_context__
    printed = full_exception_text(excinfo.value)
    for forbidden in (DB_PASSWORD, "synthetic_user", "127.0.0.1"):
        assert forbidden not in printed


def test_online_upgrade_reports_invalid_configuration_without_a_traceback(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    # No settings supplied: env.py loads them itself, as the command line does.
    monkeypatch.setenv("SMARTTRACK_ENVIRONMENT", "test")
    monkeypatch.setenv("SMARTTRACK_DATABASE_URL", f"sqlite:///{DB_PASSWORD}.db")

    with pytest.raises(CommandError, match="database_url") as excinfo:
        command.upgrade(alembic_config(), "head")

    assert DB_PASSWORD not in full_exception_text(excinfo.value)
