"""SMARTTRACK_DATABASE_URL: what is accepted, what is rejected, and what is never printed."""

import pytest
from pydantic import ValidationError

from app.config import ConfigurationError, Settings, load_settings
from app.infrastructure.database import DRIVER_NAME, Database, parse_database_url
from tests.database_support import DB_PASSWORD

VALID_URL = f"postgresql://synthetic_user:{DB_PASSWORD}@127.0.0.1:5432/synthetic"


def load(**overrides: object) -> Settings:
    return load_settings(_env_file=None, **overrides)


def test_database_is_not_configured_by_default() -> None:
    assert load(environment="development").database_url is None


@pytest.mark.parametrize(
    "url",
    [
        VALID_URL,
        f"postgresql+psycopg://synthetic_user:{DB_PASSWORD}@localhost/synthetic",
        "postgresql://synthetic_user@127.0.0.1/synthetic",
        f"postgresql://synthetic_user:{DB_PASSWORD}@127.0.0.1:5432/synthetic?sslmode=disable",
    ],
)
def test_postgresql_url_is_accepted(url: str) -> None:
    settings = load(environment="development", database_url=url)

    assert settings.database_url is not None
    assert settings.database_url.get_secret_value() == url


def test_database_url_can_come_from_the_environment(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("SMARTTRACK_ENVIRONMENT", "test")
    monkeypatch.setenv("SMARTTRACK_DATABASE_URL", VALID_URL)

    settings = load()

    assert settings.database_url is not None
    assert settings.database_url.get_secret_value() == VALID_URL


def test_url_is_always_bound_to_psycopg_3() -> None:
    url = parse_database_url(VALID_URL)

    assert url.drivername == DRIVER_NAME
    assert (url.host, url.port, url.database) == ("127.0.0.1", 5432, "synthetic")
    assert url.password == DB_PASSWORD


@pytest.mark.parametrize("port", [1, 5432, 65535])
def test_port_within_range_is_accepted(port: int) -> None:
    url = parse_database_url(f"postgresql://synthetic_user@127.0.0.1:{port}/synthetic")

    assert url.port == port


def test_port_may_be_omitted() -> None:
    assert parse_database_url("postgresql://synthetic_user@127.0.0.1/synthetic").port is None


INVALID_URLS = [
    "",
    "   ",
    "not a url",
    f"sqlite:///{DB_PASSWORD}.db",
    "sqlite://",
    "sqlite+pysqlite:///:memory:",
    f"mysql://synthetic_user:{DB_PASSWORD}@127.0.0.1/synthetic",
    f"postgresql+psycopg2://synthetic_user:{DB_PASSWORD}@127.0.0.1/synthetic",
    f"postgresql+asyncpg://synthetic_user:{DB_PASSWORD}@127.0.0.1/synthetic",
    f"postgres://synthetic_user:{DB_PASSWORD}@127.0.0.1/synthetic",
    "postgresql:///synthetic",
    f"postgresql://synthetic_user:{DB_PASSWORD}@127.0.0.1:5432",
    f"postgresql://synthetic_user:{DB_PASSWORD}@127.0.0.1:5432/",
    f"postgresql://synthetic_user:{DB_PASSWORD}@127.0.0.1:0/synthetic",
    f"postgresql://synthetic_user:{DB_PASSWORD}@127.0.0.1:65536/synthetic",
    f"postgresql://synthetic_user:{DB_PASSWORD}@127.0.0.1:99999/synthetic",
    f"postgresql://synthetic_user:{DB_PASSWORD}@127.0.0.1:-1/synthetic",
    f"postgresql://synthetic_user:{DB_PASSWORD}@127.0.0.1:port/synthetic",
]


@pytest.mark.parametrize("url", INVALID_URLS)
def test_invalid_database_url_is_rejected(url: str) -> None:
    with pytest.raises(ConfigurationError, match="database_url"):
        load(environment="development", database_url=url)


@pytest.mark.parametrize("url", INVALID_URLS)
def test_database_object_refuses_anything_but_postgresql(url: str) -> None:
    # No SQLite or in-memory fallback exists at any level.
    with pytest.raises(ValueError, match="database_url"):
        Database(url)


@pytest.mark.parametrize("url", [u for u in INVALID_URLS if DB_PASSWORD in u])
def test_rejection_message_never_quotes_the_url(url: str) -> None:
    with pytest.raises(ConfigurationError) as excinfo:
        load(environment="development", database_url=url)
    assert DB_PASSWORD not in str(excinfo.value)

    # Also when Settings is built directly and pydantic's own error is printed.
    with pytest.raises(ValidationError) as direct:
        Settings(_env_file=None, environment="development", database_url=url)
    assert DB_PASSWORD not in str(direct.value)
    assert DB_PASSWORD not in repr(direct.value)

    with pytest.raises(ValueError) as parsed:
        parse_database_url(url)
    assert DB_PASSWORD not in str(parsed.value)


def test_unrelated_validation_error_does_not_quote_the_database_url() -> None:
    with pytest.raises(ValidationError) as excinfo:
        Settings(
            _env_file=None,
            environment="development",
            database_url=VALID_URL,
            feature_ai_enabled=True,
        )

    assert DB_PASSWORD not in str(excinfo.value)
    assert DB_PASSWORD not in repr(excinfo.value)


def test_configured_url_is_masked_wherever_settings_are_shown() -> None:
    settings = load(environment="development", database_url=VALID_URL)

    for shown in (repr(settings), str(settings), str(settings.model_dump())):
        assert DB_PASSWORD not in shown
    assert DB_PASSWORD not in settings.model_dump_json()


def test_production_validation_is_unchanged_by_a_database_url() -> None:
    with pytest.raises(ConfigurationError, match="installation_id"):
        load(environment="production", database_url=VALID_URL)
