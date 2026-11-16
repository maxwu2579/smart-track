"""Shared fixtures for production-mode integration tests of the no-login edition.

A production backend authenticates the station (its credential) and nothing else:
there are no user accounts, sessions or licenses.
"""
import pytest

from app.application import product_configuration
from tests.conftest import loopback_client
from tests.database_support import TEST_DATABASE_URL


@pytest.fixture
def setup(clean_database):
    """Two Factories over the guarded test database: (database, factory, other)."""
    factory = product_configuration.create_factory(clean_database, code="A", name="A")
    other = product_configuration.create_factory(clean_database, code="B", name="B")
    return clean_database, factory, other


def production_client(setup, make_app):
    """A station-scoped production app and the station's Authorization header."""
    from app.application import stations

    database, factory, *_ = setup
    _, credential = stations.add_station(database, factory_code=factory.code, code="ST1", name="Station")
    app = make_app(environment="production", installation_id="synthetic-no-login", database_url=TEST_DATABASE_URL)
    return loopback_client(app), {"Authorization": f"Bearer {credential}"}
