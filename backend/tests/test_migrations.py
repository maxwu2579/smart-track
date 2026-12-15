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
from tests.database_support import DB_PASSWORD, TEST_DATABASE_URL, full_exception_text, unreachable_database_url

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

    assert scripts.get_heads() == ["0021"]
    assert scripts.get_bases() == ["0001"]
    assert scripts.get_revision("0001").down_revision is None
    assert scripts.get_revision("0002").down_revision == "0001"
    assert scripts.get_revision("0003").down_revision == "0002"
    assert scripts.get_revision("0004").down_revision == "0003"
    assert scripts.get_revision("0005").down_revision == "0004"
    assert scripts.get_revision("0006").down_revision == "0005"
    assert scripts.get_revision("0007").down_revision == "0006"
    assert scripts.get_revision("0008").down_revision == "0007"
    assert scripts.get_revision("0009").down_revision == "0008"
    assert scripts.get_revision("0010").down_revision == "0009"
    assert scripts.get_revision("0011").down_revision == "0010"
    assert scripts.get_revision("0012").down_revision == "0011"
    assert scripts.get_revision("0013").down_revision == "0012"
    assert scripts.get_revision("0014").down_revision == "0013"
    assert scripts.get_revision("0015").down_revision == "0014"
    assert scripts.get_revision("0016").down_revision == "0015"
    assert scripts.get_revision("0017").down_revision == "0016"
    assert scripts.get_revision("0018").down_revision == "0017"
    assert scripts.get_revision("0019").down_revision == "0018"


def test_only_the_reviewed_tables_are_defined() -> None:
    # Factory, Product and profile versions (1.1B); Batch and its Product
    # association (1.1C); the global Barcode store and the event receipts
    # (1.1D); scan decisions, Reject Requests, Scan History and the History
    # setting log (1.1E); the Batch field catalogue (1.1G-M1); operator fixed
    # fields and their versions (1.1G-M2), and Factory-scoped export templates (0011).
    assert set(Base.metadata.tables) == {
        "license_keys",
        "license_state",
        "export_templates",
        "user_accounts",
        "user_sessions",
        "audit_events",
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
        "batch_field_catalog",
        "custom_fields",
        "custom_field_versions",
        # Revision 0009: stations and their credential digests.
        "stations",
        "station_credentials",
        # Revision 0015: SAP -> DN mappings and the picklist import settings.
        "sap_mappings",
        "sap_import_settings",
        # Revision 0017: the automatic export into the outgoing folder.
        "factory_role_features",
        "sap_export_settings",
        "sap_export_requests",
        "sap_export_files",
        "sap_exported_scans",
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
        "batch_field_catalog",
        "custom_fields",
        "custom_field_versions",
        "stations",
        "station_credentials",
        "user_accounts",
        "user_sessions",
        "audit_events",
        "license_keys",
        "license_state",
    ):
        assert f"CREATE TABLE {table} (" in sql
    # Alembic bookkeeping and the reviewed application tables; nothing else.
    assert sql.count("CREATE TABLE") == 30  # 0015 adds the two SAP mapping tables, 0017 the four export tables.
    assert "DROP TABLE" not in sql
    # 0010 replaces fixed-name checks (3); 0020 frees fixed field names (5: two per field table, one in the catalog);
    # 0021 lets the Reject Request of a NO_READ have an empty Barcode (1).
    assert sql.count("DROP CONSTRAINT") == 9


def test_profile_limits_are_required_and_have_no_default_in_the_schema() -> None:
    config = alembic_config()

    command.upgrade(config, "head", sql=True)

    sql = config.output_buffer.getvalue()
    assert "min_camera_score NUMERIC NOT NULL" in sql
    assert "expected_camera_count INTEGER NOT NULL" in sql
    # Defaults cover creation/change timestamps and the template's xlsx/version defaults. No
    # result, reason, state or History value is ever defaulted by the schema.
    assert sql.count(" DEFAULT ") == 41  # 0018 adds History-format and UTC+8 defaults for new export settings.
    assert sql.count("created_at TIMESTAMP WITH TIME ZONE DEFAULT now() NOT NULL") == 18  # 0017 adds sap_export_files.created_at.
    assert sql.count("\n    changed_at TIMESTAMP WITH TIME ZONE DEFAULT now() NOT NULL") == 1
    assert sql.count("first_seen_at TIMESTAMP WITH TIME ZONE DEFAULT now() NOT NULL") == 1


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
        # Revision 0009, nullable: no owner is invented for an earlier event.
        "station_id",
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
    # Revision 0006 (1.1G-M1) later adds the two traceability columns; see below.
    assert set(Base.metadata.tables["scan_history"].columns.keys()) == {
        "source_event_id",
        "barcode",
        "camera_score",
        "camera_count",
        "captured_at",
        "created_at",
        "camera_fields",
        "camera_field_issues",
        "fixed_fields",
        "operator_user_id",
        "operator_username",
        # Revision 0016: the scan-time SAP snapshot.
        "sap_code",
        "dn_number",
        "customer",
        "carton_extra",
    }
    assert set(Base.metadata.tables["history_setting_changes"].columns.keys()) == {
        "id",
        "enabled",
        "changed_at",
    }
    # The 1.1D tables did not gain a column here (revision 0009 adds event_receipts.station_id).
    assert len(Base.metadata.tables["event_receipts"].columns) == 9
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


def test_camera_field_revision_adds_two_nullable_columns_and_the_catalogue_only() -> None:
    config = alembic_config()

    command.upgrade(config, "0005:0006", sql=True)

    sql = config.output_buffer.getvalue()
    # No column per Camera key: two JSONB columns, nullable, without default or back-fill.
    assert "ALTER TABLE scan_history ADD COLUMN camera_fields JSONB;" in sql
    assert "ALTER TABLE scan_history ADD COLUMN camera_field_issues JSONB;" in sql
    assert "jsonb_typeof(camera_fields) = 'array'" in sql
    assert "jsonb_typeof(camera_field_issues) = 'array'" in sql
    assert "UPDATE scan_history" not in sql
    assert sql.count("CREATE TABLE") == 1
    assert sql.count("ALTER TABLE") == 4
    assert "DROP " not in sql
    assert "CREATE INDEX" not in sql
    assert "CREATE UNIQUE INDEX" not in sql
    for kept in ("event_receipts (", "global_barcodes", "scan_decisions", "reject_requests ("):
        assert f"ALTER TABLE {kept}" not in sql


def test_catalogue_identity_is_case_insensitive_under_the_c_collation_only() -> None:
    # L-04 at the schema level: every name column is COLLATE "C", the key is the
    # "C" lower-casing of the display spelling, and the primary key is on the key.
    config = alembic_config()

    command.upgrade(config, "0005:0006", sql=True)

    sql = config.output_buffer.getvalue()
    assert 'source VARCHAR(8) COLLATE "C" NOT NULL' in sql
    assert 'name_key VARCHAR(64) COLLATE "C" NOT NULL' in sql
    assert 'display_name VARCHAR(64) COLLATE "C" NOT NULL' in sql
    assert "CONSTRAINT pk_batch_field_catalog PRIMARY KEY (batch_id, source, name_key)" in sql
    assert 'CONSTRAINT ck_batch_field_catalog_name_key_folded CHECK (name_key = lower(display_name COLLATE "C"))' in sql
    assert (
        "CONSTRAINT ck_batch_field_catalog_display_name_syntax"
        " CHECK ((display_name COLLATE \"C\") ~ '^[A-Za-z][A-Za-z0-9_.-]{0,63}$')" in sql
    )
    assert "CONSTRAINT ck_batch_field_catalog_source_known CHECK (source IN ('CAMERA', 'FIXED'))" in sql
    assert "ordinal BIGINT GENERATED ALWAYS AS IDENTITY" in sql
    assert "CONSTRAINT uq_batch_field_catalog_ordinal UNIQUE (ordinal)" in sql
    # Every lower() in the revision is applied under "C" (L-07 for the schema).
    assert sql.count("lower(") == sql.count('lower(display_name COLLATE "C")') == 1
    assert "citext" not in sql.lower()
    assert set(Base.metadata.tables["batch_field_catalog"].columns.keys()) == {
        "batch_id",
        "source",
        "name_key",
        "display_name",
        "ordinal",
        "first_source_event_id",
        "first_seen_at",
    }


def test_offline_downgrade_of_the_camera_field_revision_touches_nothing_else() -> None:
    config = alembic_config()

    command.downgrade(config, "0006:0005", sql=True)

    sql = config.output_buffer.getvalue()
    assert sql.count("DROP TABLE") == 1
    assert "DROP TABLE batch_field_catalog;" in sql
    assert "ALTER TABLE scan_history DROP COLUMN camera_field_issues;" in sql
    assert "ALTER TABLE scan_history DROP COLUMN camera_fields;" in sql
    for kept in ("global_barcodes", "event_receipts", "scan_decisions", "reject_requests", "batches"):
        assert f"DROP TABLE {kept}" not in sql
        assert f"ALTER TABLE {kept}" not in sql


def test_fixed_field_revision_adds_two_tables_one_column_and_alters_nothing_else() -> None:
    config = alembic_config()

    command.upgrade(config, "0006:0007", sql=True)

    sql = config.output_buffer.getvalue()
    assert sql.count("CREATE TABLE") == 2
    assert "CREATE TABLE custom_fields (" in sql
    assert "CREATE TABLE custom_field_versions (" in sql
    assert "ALTER TABLE scan_history ADD COLUMN fixed_fields JSONB;" in sql
    assert "jsonb_typeof(fixed_fields) = 'array'" in sql
    assert "UPDATE scan_history" not in sql
    assert "DROP " not in sql
    # Only scan_history is altered; revision 0006's catalogue is untouched.
    assert sql.count("ALTER TABLE") == 2
    assert "batch_field_catalog" not in sql


def test_fixed_field_names_use_the_m1_c_collation_identity_and_one_enabled_name_per_target() -> None:
    config = alembic_config()

    command.upgrade(config, "0006:0007", sql=True)

    sql = config.output_buffer.getvalue()
    for table in ("custom_fields", "custom_field_versions"):
        assert f'CONSTRAINT ck_{table}_name_key_folded CHECK (name_key = lower(name COLLATE "C"))' in sql
        assert (
            f"CONSTRAINT ck_{table}_name_syntax CHECK ((name COLLATE \"C\") ~ '^[A-Za-z][A-Za-z0-9_.-]{{0,63}}$')"
            in sql
        )
        assert f"CONSTRAINT ck_{table}_name_not_reserved CHECK (name_key NOT IN (" in sql
        assert f"CONSTRAINT ck_{table}_value_text CHECK (char_length(value) BETWEEN 1 AND 256" in sql
    assert sql.count('name VARCHAR(64) COLLATE "C" NOT NULL') == 2
    assert sql.count('name_key VARCHAR(64) COLLATE "C" NOT NULL') == 2
    assert 'scope VARCHAR(8) COLLATE "C" NOT NULL' in sql
    assert (
        "CREATE UNIQUE INDEX uq_custom_fields_enabled_name ON custom_fields (scope, target_id, name_key)"
        " WHERE enabled;" in sql
    )
    assert "FOREIGN KEY(product_id, factory_id) REFERENCES products (id, factory_id)" in sql
    assert "FOREIGN KEY(batch_id, factory_id) REFERENCES batches (id, factory_id)" in sql
    assert "CONSTRAINT ck_custom_fields_target_id_matches CHECK (target_id = COALESCE(batch_id, product_id, factory_id))" in sql
    assert sql.count("lower(") == sql.count('lower(name COLLATE "C")') == 2
    assert "citext" not in sql.lower()


def test_offline_downgrade_of_the_fixed_field_revision_touches_nothing_else() -> None:
    config = alembic_config()

    command.downgrade(config, "0007:0006", sql=True)

    sql = config.output_buffer.getvalue()
    assert sql.count("DROP TABLE") == 2
    assert "DROP TABLE custom_field_versions;" in sql
    assert "DROP TABLE custom_fields;" in sql
    assert "ALTER TABLE scan_history DROP COLUMN fixed_fields;" in sql
    for kept in ("batch_field_catalog", "global_barcodes", "event_receipts", "scan_decisions", "reject_requests"):
        assert f"DROP TABLE {kept}" not in sql
    assert "camera_fields" not in sql


HISTORY_INDEXES = {
    "ix_event_receipts_created_at": ("event_receipts", "(created_at, source_event_id)"),
    "ix_event_receipts_batch_id_created_at": ("event_receipts", "(batch_id, created_at, source_event_id)"),
    "ix_event_receipts_product_id_created_at": ("event_receipts", "(product_id, created_at, source_event_id)"),
    "ix_scan_history_barcode": ("scan_history", "(barcode)"),
}


def test_history_index_revision_creates_four_indexes_and_changes_nothing_else() -> None:
    config = alembic_config()

    command.upgrade(config, "0007:0008", sql=True)

    sql = config.output_buffer.getvalue()
    assert sql.count("CREATE INDEX") == 4
    for name, (table, columns) in HISTORY_INDEXES.items():
        assert f"CREATE INDEX {name} ON {table} {columns};" in sql
    # No data is touched: the only UPDATE is Alembic's own version bookkeeping.
    data = sql.replace("UPDATE alembic_version SET version_num='0008' WHERE alembic_version.version_num = '0007';", "")
    for forbidden in ("CREATE TABLE", "ALTER TABLE", "DROP ", "UPDATE ", "INSERT ", "DELETE ", "UNIQUE"):
        assert forbidden not in data


def test_offline_downgrade_of_the_history_index_revision_drops_only_those_indexes() -> None:
    config = alembic_config()

    command.downgrade(config, "0008:0007", sql=True)

    sql = config.output_buffer.getvalue()
    assert sql.count("DROP INDEX") == 4
    for name in HISTORY_INDEXES:
        assert f"DROP INDEX {name};" in sql
    assert "DROP TABLE" not in sql
    assert "ALTER TABLE" not in sql


def test_station_revision_adds_two_tables_and_one_nullable_column_only() -> None:
    config = alembic_config()

    command.upgrade(config, "0008:0009", sql=True)

    sql = config.output_buffer.getvalue()
    assert sql.count("CREATE TABLE") == 2
    assert "CREATE TABLE stations (" in sql
    assert "CREATE TABLE station_credentials (" in sql
    assert "ALTER TABLE event_receipts ADD COLUMN station_id UUID;" in sql
    assert "CREATE UNIQUE INDEX uq_station_credentials_active_station ON station_credentials (station_id) WHERE revoked_at IS NULL;" in sql
    # Only digests: no column could hold a credential in clear.
    assert "secret_sha256 VARCHAR(64) NOT NULL" in sql
    data = sql.replace("UPDATE alembic_version SET version_num='0009' WHERE alembic_version.version_num = '0008';", "")
    # Existing rows are not touched: no owner is invented for an earlier event.
    for forbidden in ("DROP ", "UPDATE ", "INSERT ", "DELETE FROM", "NOT NULL DEFAULT", "SET NOT NULL"):
        assert forbidden not in data


def test_offline_downgrade_of_the_station_revision_touches_nothing_else() -> None:
    config = alembic_config()

    command.downgrade(config, "0009:0008", sql=True)

    sql = config.output_buffer.getvalue()
    assert "ALTER TABLE event_receipts DROP COLUMN station_id;" in sql
    assert sql.count("DROP TABLE") == 2
    assert "DROP TABLE station_credentials;" in sql
    assert "DROP TABLE stations;" in sql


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


def test_history_export_revision_adds_explicit_source_offset_and_preserves_existing_templates() -> None:
    config = alembic_config()
    command.upgrade(config, "0017:0018", sql=True)
    sql = config.output_buffer.getvalue()
    assert "ADD COLUMN columns_from VARCHAR(8) DEFAULT 'history' NOT NULL" in sql
    assert "ADD COLUMN utc_offset_minutes INTEGER DEFAULT 480 NOT NULL" in sql
    assert "UPDATE sap_export_settings SET columns_from = 'template'" in sql
    assert "columns_from IN ('history', 'template')" in sql
    assert "utc_offset_minutes BETWEEN -720 AND 840 AND utc_offset_minutes % 15 = 0" in sql
    assert "DROP " not in sql and "DELETE " not in sql
    config = alembic_config()
    command.downgrade(config, "0018:0017", sql=True)
    sql = config.output_buffer.getvalue()
    assert "ALTER TABLE sap_export_settings DROP COLUMN utc_offset_minutes" in sql
    assert "ALTER TABLE sap_export_settings DROP COLUMN columns_from" in sql
    assert "DROP TABLE" not in sql


@pytest.mark.skipif(not TEST_DATABASE_URL, reason="STV2_TEST_DATABASE_URL is not set")
def test_history_export_migration_keeps_deleted_template_configurations_in_template_mode(clean_database) -> None:
    import uuid

    from sqlalchemy import text

    settings = Settings(_env_file=None, environment="test", database_url=TEST_DATABASE_URL)
    config = alembic_config(settings)
    # Only this test's guarded database is downgraded, then restored before fixture cleanup.
    command.downgrade(config, "0017")
    try:
        first, second = uuid.uuid4(), uuid.uuid4()
        template_id = uuid.uuid4()
        with clean_database.transaction() as session:
            for identifier, code in ((first, "OLD"), (second, "DELETED")):
                session.execute(text("INSERT INTO factories (id, code, name) VALUES (:id, :code, :code)"),
                                {"id": identifier, "code": code})
            session.execute(text("INSERT INTO export_templates (id, factory_id, name, name_key, utc_offset_minutes, columns) "
                                 "VALUES (:id, :factory, 'CSV', 'csv', -330, '[{\"source\":\"barcode\",\"header\":\"Code\"}]')"),
                            {"id": template_id, "factory": first})
            for identifier, template in ((first, template_id), (second, None)):
                session.execute(text("INSERT INTO sap_export_settings (factory_id, outgoing_folder, staging_folder, template_id, mode) "
                                     "VALUES (:id, 'synthetic-outgoing', 'synthetic-staging', :template, 'UNLOCK')"),
                                {"id": identifier, "template": template})
        command.upgrade(config, "0018")
        with clean_database.session() as session:
            rows = session.execute(text("SELECT factory_id, columns_from, template_id, utc_offset_minutes FROM sap_export_settings")).all()
            assert {row.factory_id: (row.columns_from, row.template_id, row.utc_offset_minutes) for row in rows} == {
                first: ("template", template_id, 480), second: ("template", None, 480)}
    finally:
        command.upgrade(config, "head")


@pytest.mark.skipif(not TEST_DATABASE_URL, reason="STV2_TEST_DATABASE_URL is not set")
def test_feature_permission_upgrade_and_downgrade_preserve_export_grants(clean_database):
    import uuid
    from sqlalchemy import text
    from app.domain.permissions import FEATURES

    config = alembic_config(Settings(_env_file=None, environment="test", database_url=TEST_DATABASE_URL))
    command.downgrade(config, "0018")
    first, second = uuid.uuid4(), uuid.uuid4()
    try:
        with clean_database.transaction() as session:
            for identifier, code in ((first, "GRANTED"), (second, "CLOSED")):
                session.execute(text("INSERT INTO factories (id, code, name) VALUES (:id, :code, :code)"),
                                {"id": identifier, "code": code})
            for name, factory, granted in (("old1", first, True), ("old2", first, False), ("old3", second, False)):
                session.execute(text("INSERT INTO user_accounts (id, factory_id, username, username_key, display_name, role, password_hash, can_export_history) "
                                     "VALUES (:id, :factory, :name, :name, :name, 'OPERATOR', 'synthetic-hash', :granted)"),
                                {"id": uuid.uuid4(), "factory": factory, "name": name, "granted": granted})
        command.upgrade(config, "head")
        with clean_database.transaction() as session:
            rows = session.execute(text("SELECT factory_id, role, feature FROM factory_role_features")).all()
            for factory in (first, second):
                assert {feature for owner, role, feature in rows if owner == factory and role == "FACTORY_ADMIN"} == set(FEATURES)
            assert {(owner, feature) for owner, role, feature in rows if role == "OPERATOR"} == {(first, "history_export")}
            columns = session.execute(text("SELECT column_name FROM information_schema.columns WHERE table_name = 'user_accounts'")).scalars().all()
            assert "can_export_history" not in columns
            new_factory = uuid.uuid4()
            session.execute(text("INSERT INTO factories (id, code, name) VALUES (:id, 'NEW', 'New')"), {"id": new_factory})
            assert session.execute(text("SELECT count(*) FROM factory_role_features WHERE factory_id = :id"), {"id": new_factory}).scalar_one() == 0
        command.downgrade(config, "0018")
        with clean_database.session() as session:
            assert dict(session.execute(text("SELECT username, can_export_history FROM user_accounts")).all()) == {
                "old1": True, "old2": True, "old3": False}
    finally:
        command.upgrade(config, "head")
