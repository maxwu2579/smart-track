"""Shared helpers for the database tests. Synthetic values only."""

import os
import socket
import traceback
from collections.abc import Iterable

from dotenv import dotenv_values
from sqlalchemy import URL, text

from app.config import REPO_ROOT
from app.infrastructure.database import Database, parse_database_url

# A synthetic password that must never reach an error message, a response or a log.
DB_PASSWORD = "SYNTHETIC_DB_PASSWORD_4d2e"


def unused_loopback_port() -> int:
    """A loopback port nothing listens on, so a connection attempt is refused."""
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as probe:
        probe.bind(("127.0.0.1", 0))
        return probe.getsockname()[1]


def unreachable_database_url() -> str:
    """A well-formed URL for a PostgreSQL server that does not exist."""
    return f"postgresql://synthetic_user:{DB_PASSWORD}@127.0.0.1:{unused_loopback_port()}/synthetic"


def full_exception_text(exc: BaseException) -> str:
    """Everything a traceback of this exception would print, causes included."""
    return "".join(traceback.format_exception(exc))


# --- integration-test target safety ----------------------------------------
#
# The integration tests create and drop schema objects. Everything below exists
# to make sure they can only ever do that in a dedicated local test database.

TEST_URL_VARIABLE = "STV2_TEST_DATABASE_URL"
ENVIRONMENT_VARIABLE = "SMARTTRACK_ENVIRONMENT"
APPLICATION_URL_VARIABLE = "SMARTTRACK_DATABASE_URL"

_LOCAL_HOSTS = frozenset({"127.0.0.1", "localhost", "::1"})
_REQUIRED_NAME_SUFFIX = "_test"
_FORBIDDEN_DATABASE_NAMES = frozenset(
    {
        "smarttrack",
        "smarttrack_dev",
        "smarttrack_prod",
        "smarttrack_production",
        "postgres",
        "template0",
        "template1",
    }
)
_FORBIDDEN_NAME_PARTS = frozenset({"dev", "development", "prod", "production", "live", "staging"})
_FORBIDDEN_ROLES = frozenset({"postgres"})
_DEFAULT_PORT = 5432


class UnsafeTestDatabaseError(Exception):
    """The integration tests refuse this target. The message never quotes a URL."""


def _target(url: URL) -> tuple[str, int, str]:
    host = "loopback" if (url.host or "").lower() in _LOCAL_HOSTS else (url.host or "").lower()
    return host, url.port or _DEFAULT_PORT, (url.database or "").lower()


def check_integration_target(
    test_url: str, *, environment: str | None, application_urls: Iterable[str | None]
) -> URL:
    """Returns the parsed test URL, or raises UnsafeTestDatabaseError.

    `environment` is the process value of SMARTTRACK_ENVIRONMENT, and
    `application_urls` every database URL the application itself is configured
    with (process environment and the repo `.env`).
    """
    if environment != "test":
        raise UnsafeTestDatabaseError(
            f"{ENVIRONMENT_VARIABLE} must be set to 'test' explicitly to run integration tests"
        )
    try:
        url = parse_database_url(test_url)
    except ValueError:
        raise UnsafeTestDatabaseError(
            f"{TEST_URL_VARIABLE} is not a valid PostgreSQL URL"
        ) from None

    if (url.host or "").lower() not in _LOCAL_HOSTS:
        raise UnsafeTestDatabaseError("the test database must be on the local machine")

    name = (url.database or "").lower()
    if not name.endswith(_REQUIRED_NAME_SUFFIX):
        raise UnsafeTestDatabaseError(
            f"the test database name must end with '{_REQUIRED_NAME_SUFFIX}'"
        )
    if name in _FORBIDDEN_DATABASE_NAMES or _FORBIDDEN_NAME_PARTS & set(name.split("_")):
        raise UnsafeTestDatabaseError(
            "the test database name looks like a development or production database"
        )

    if not url.username:
        raise UnsafeTestDatabaseError("the test URL must name a dedicated test role")
    if url.username.lower() in _FORBIDDEN_ROLES:
        raise UnsafeTestDatabaseError("the test role must not be a PostgreSQL administrator")

    for application_url in application_urls:
        if not application_url:
            continue
        try:
            application = parse_database_url(application_url)
        except ValueError:
            raise UnsafeTestDatabaseError(
                f"{APPLICATION_URL_VARIABLE} is set but cannot be compared with the test target"
            ) from None
        if _target(application) == _target(url):
            raise UnsafeTestDatabaseError(
                "the test database is the database the application is configured to use"
            )
    return url


def check_connected_target(database: Database, expected: URL) -> None:
    """Asks the server itself what the tests are connected to, before they change anything."""
    with database.session() as session:
        name, superuser = session.execute(
            text(
                "SELECT current_database(), rolsuper FROM pg_roles WHERE rolname = current_user"
            )
        ).one()
    if name.lower() != (expected.database or "").lower():
        raise UnsafeTestDatabaseError("connected to a different database than the one named")
    if superuser:
        raise UnsafeTestDatabaseError("the test role must not be a PostgreSQL superuser")


def configured_application_urls() -> list[str | None]:
    """Database URLs the application would use: process environment and repo `.env`."""
    from_file = dotenv_values(REPO_ROOT / ".env").get(APPLICATION_URL_VARIABLE)
    return [os.environ.get(APPLICATION_URL_VARIABLE), from_file]


# Every application table, children before parents: the order in which the
# integration tests may drop or empty them (in the guarded test database only).
APPLICATION_TABLES = (
    "factory_role_features",
    "sap_exported_scans",
    "sap_export_files",
    "sap_export_requests",
    "sap_export_settings",
    "sap_import_settings",
    "sap_mappings",
    "license_keys",
    "license_state",
    "audit_events",
    "user_sessions",
    "user_accounts",
    "export_templates",
    "custom_field_versions",
    "custom_fields",
    "batch_field_catalog",
    "history_setting_changes",
    "scan_history",
    "reject_requests",
    "scan_decisions",
    "global_barcodes",
    "event_receipts",
    "station_credentials",
    "stations",
    "batch_products",
    "batches",
    "barcode_profile_versions",
    "products",
    "factories",
)

# Captured at import, before any fixture removes SMARTTRACK_* from the environment.
TEST_DATABASE_URL = os.environ.get(TEST_URL_VARIABLE)
PROCESS_ENVIRONMENT = os.environ.get(ENVIRONMENT_VARIABLE)
APPLICATION_DATABASE_URLS = configured_application_urls()
