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

    assert scripts.get_heads() == ["0001"]
    assert scripts.get_bases() == ["0001"]
    assert scripts.get_revision("0001").down_revision is None


def test_no_application_table_is_defined_yet() -> None:
    assert list(Base.metadata.tables) == []


def test_offline_upgrade_generates_sql_without_any_database() -> None:
    config = alembic_config()

    command.upgrade(config, "head", sql=True)

    sql = config.output_buffer.getvalue()
    assert "CREATE TABLE alembic_version" in sql
    assert "INSERT INTO alembic_version (version_num) VALUES ('0001')" in sql
    # The baseline creates nothing but Alembic's own bookkeeping table.
    assert sql.count("CREATE TABLE") == 1
    assert "DROP " not in sql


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
