"""Guarded PostgreSQL checks for the fixed-field name migration."""
import pytest
from alembic import command
from alembic.util import CommandError
from sqlalchemy import text
from app.application.custom_fields import create_custom_field, DuplicateFieldNameError
from app.application.product_configuration import create_factory
from app.config import Settings
from tests.conftest import default_schema_tables
from tests.database_support import APPLICATION_TABLES, TEST_DATABASE_URL
from tests.test_migrations import alembic_config

pytestmark = pytest.mark.skipif(not TEST_DATABASE_URL, reason="PostgreSQL test database not configured")


def test_upgrade_fixed_names_and_downgrade(integration_database):
    db = integration_database
    assert default_schema_tables(db) == set(), "test database must be empty"
    config = alembic_config(Settings(_env_file=None, environment="test", database_url=TEST_DATABASE_URL))
    try:
        command.upgrade(config, "head")
        factory = create_factory(db, code="FCJK", name="Synthetic")
        field = create_custom_field(db, factory_id=factory.id, scope="FACTORY", target_id=factory.id,
                                    name="\u5ba2\u6237", value="test")
        assert field.name == "\u5ba2\u6237"
        with pytest.raises(DuplicateFieldNameError):
            create_custom_field(db, factory_id=factory.id, scope="FACTORY", target_id=factory.id,
                                name="\u5ba2\u6237", value="test")
        with pytest.raises(CommandError, match="fixed field names do not satisfy"):
            command.downgrade(config, "0009")
        with db.transaction() as session:
            session.execute(text("UPDATE custom_fields SET name='Customer', name_key='customer'"))
        # Even if the current name is ASCII, an old version must prevent downgrade.
        with pytest.raises(CommandError, match="fixed field names do not satisfy"):
            command.downgrade(config, "0009")
        with db.transaction() as session:
            session.execute(text("UPDATE custom_field_versions SET name='Customer', name_key='customer'"))
        # A scan records the fixed name in the Batch catalogue as well.
        from tests.test_history_integration import World
        from sqlalchemy.exc import IntegrityError
        world = World(db)
        create_custom_field(db, factory_id=world.f1, scope="BATCH", target_id=world.b1,
                            name="\u5ba2\u6237", value="test")
        world.scan("SYN-CJK-MIGRATION")
        with pytest.raises(IntegrityError):
            with db.transaction() as session:
                session.execute(text("UPDATE batch_field_catalog SET source='CAMERA' WHERE source='FIXED'"))
        with db.transaction() as session:
            session.execute(text("UPDATE custom_field_versions SET name='CustomerX', name_key='customerx' WHERE name_key=:key"), {"key": "\u5ba2\u6237"})
            session.execute(text("UPDATE custom_fields SET name='CustomerX', name_key='customerx' WHERE name_key=:key"), {"key": "\u5ba2\u6237"})
        with pytest.raises(CommandError, match="fixed field names do not satisfy"):
            command.downgrade(config, "0009")
        with db.transaction() as session:
            session.execute(text("UPDATE batch_field_catalog SET display_name='CustomerX', name_key='customerx' WHERE source='FIXED'"))
        command.downgrade(config, "0009")
        with db.session() as session:
            defs = session.execute(text("SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname IN "
                "('ck_custom_fields_name_syntax','ck_custom_field_versions_name_syntax',"
                "'ck_batch_field_catalog_display_name_syntax')")).scalars().all()
            assert len(defs) == 3 and all("0,63" in value for value in defs)
        command.upgrade(config, "head")
    finally:
        with db.transaction() as session:
            session.execute(text(f"DROP TABLE IF EXISTS {', '.join(APPLICATION_TABLES)}, alembic_version"))
    assert default_schema_tables(db) == set()
