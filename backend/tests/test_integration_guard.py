"""The safety guard in front of the PostgreSQL integration tests. No server needed."""

import pytest

from tests.database_support import DB_PASSWORD, UnsafeTestDatabaseError, check_integration_target

SAFE = f"postgresql://smarttrack_test_user:{DB_PASSWORD}@127.0.0.1:5432/smarttrack_integration_test"
APPLICATION = f"postgresql://smarttrack_app:{DB_PASSWORD}@127.0.0.1:5432/smarttrack_dev"


def check(url: str = SAFE, environment: str | None = "test", application_urls=(APPLICATION,)):
    return check_integration_target(url, environment=environment, application_urls=application_urls)


def test_dedicated_local_test_database_is_accepted() -> None:
    url = check()

    assert url.database == "smarttrack_integration_test"
    assert url.username == "smarttrack_test_user"


def test_accepted_without_any_application_database_configured() -> None:
    assert check(application_urls=(None, "")).database == "smarttrack_integration_test"


def test_password_may_be_left_to_the_local_password_file() -> None:
    assert check("postgresql://smarttrack_test_user@localhost/smarttrack_integration_test")


@pytest.mark.parametrize("environment", [None, "", "development", "production", "Test", "TEST"])
def test_environment_must_be_test_explicitly(environment: str | None) -> None:
    with pytest.raises(UnsafeTestDatabaseError, match="SMARTTRACK_ENVIRONMENT"):
        check(environment=environment)


@pytest.mark.parametrize(
    "database",
    [
        "smarttrack_dev",
        "smarttrack",
        "smarttrack_prod",
        "smarttrack_production",
        "postgres",
        "template1",
        "smarttrack_integration",
        "test_smarttrack",
        "smarttrack_dev_test",
        "smarttrack_prod_test",
        "smarttrack_production_test",
        "SmartTrack_Dev_Test",
        "live_test",
    ],
)
def test_development_and_production_databases_are_refused(database: str) -> None:
    with pytest.raises(UnsafeTestDatabaseError, match="database name"):
        check(f"postgresql://smarttrack_test_user:{DB_PASSWORD}@127.0.0.1:5432/{database}")


@pytest.mark.parametrize("host", ["192.168.3.100", "db.example.invalid", "10.0.0.5", "0.0.0.0"])
def test_remote_hosts_are_refused(host: str) -> None:
    with pytest.raises(UnsafeTestDatabaseError, match="local machine"):
        check(f"postgresql://smarttrack_test_user:{DB_PASSWORD}@{host}:5432/smarttrack_integration_test")


@pytest.mark.parametrize("role", ["postgres", "POSTGRES"])
def test_administrator_role_is_refused(role: str) -> None:
    with pytest.raises(UnsafeTestDatabaseError, match="administrator"):
        check(f"postgresql://{role}:{DB_PASSWORD}@127.0.0.1:5432/smarttrack_integration_test")


def test_url_without_a_role_is_refused() -> None:
    with pytest.raises(UnsafeTestDatabaseError, match="role"):
        check("postgresql://127.0.0.1:5432/smarttrack_integration_test")


@pytest.mark.parametrize(
    "application_url",
    [
        SAFE,
        "postgresql://another_user:other@127.0.0.1:5432/smarttrack_integration_test",
        "postgresql+psycopg://another_user:other@localhost/smarttrack_integration_test",
        "postgresql://another_user:other@[::1]:5432/SMARTTRACK_INTEGRATION_TEST",
    ],
)
def test_the_applications_own_database_is_refused(application_url: str) -> None:
    with pytest.raises(UnsafeTestDatabaseError, match="application is configured"):
        check(application_urls=(None, application_url))


def test_same_name_on_another_port_is_a_different_database() -> None:
    other_port = "postgresql://another_user:other@127.0.0.1:5433/smarttrack_integration_test"

    assert check(application_urls=(other_port,))


def test_uncomparable_application_url_is_refused() -> None:
    with pytest.raises(UnsafeTestDatabaseError, match="cannot be compared"):
        check(application_urls=(f"sqlite:///{DB_PASSWORD}.db",))


@pytest.mark.parametrize(
    "url",
    [
        f"sqlite:///{DB_PASSWORD}_test.db",
        f"mysql://user:{DB_PASSWORD}@127.0.0.1/smarttrack_integration_test",
        f"postgresql://user:{DB_PASSWORD}@127.0.0.1:70000/smarttrack_integration_test",
        "not a url",
    ],
)
def test_invalid_test_url_is_refused(url: str) -> None:
    with pytest.raises(UnsafeTestDatabaseError, match="STV2_TEST_DATABASE_URL"):
        check(url)


@pytest.mark.parametrize(
    "kwargs",
    [
        {"environment": "production"},
        {"url": f"postgresql://u:{DB_PASSWORD}@127.0.0.1/smarttrack_dev"},
        {"url": f"postgresql://u:{DB_PASSWORD}@10.0.0.5/smarttrack_integration_test"},
        {"url": f"postgresql://postgres:{DB_PASSWORD}@127.0.0.1/smarttrack_integration_test"},
        {"application_urls": (SAFE,)},
        {"application_urls": (f"sqlite:///{DB_PASSWORD}.db",)},
        {"url": f"sqlite:///{DB_PASSWORD}_test.db"},
    ],
)
def test_refusal_never_quotes_a_url_or_password(kwargs: dict[str, object]) -> None:
    with pytest.raises(UnsafeTestDatabaseError) as excinfo:
        check(**kwargs)

    assert DB_PASSWORD not in str(excinfo.value)
    assert "://" not in str(excinfo.value)
