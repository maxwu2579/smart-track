"""Factory, Product and Barcode Profile versions against the real PostgreSQL test database.

Skipped unless STV2_TEST_DATABASE_URL is set. The database is reached only
through the guarded `integration_database` fixture (tests/conftest.py), which
refuses anything but the dedicated local test database.

The module applies every migration to the default schema once, empties the three
tables after each test, and removes the schema again at the end. It refuses to
start if migration history or application tables are already present. Synthetic
data only.
"""

import uuid
from collections.abc import Callable, Iterator
from concurrent.futures import ThreadPoolExecutor
from decimal import Decimal

import pytest
from alembic import command
from fastapi import FastAPI
from fastapi.testclient import TestClient
from sqlalchemy import text
from sqlalchemy.exc import IntegrityError

from app.application import product_configuration as use_cases
from app.config import Settings
from app.infrastructure.database import Database
from tests.conftest import loopback_client
from tests.database_support import TEST_DATABASE_URL
from tests.test_migrations import alembic_config

pytestmark = pytest.mark.skipif(
    not TEST_DATABASE_URL,
    reason="PostgreSQL integration not verified: STV2_TEST_DATABASE_URL is not set",
)

TABLES = ("barcode_profile_versions", "products", "factories")


def _default_schema_tables(database: Database) -> set[str]:
    with database.session() as session:
        return set(
            session.execute(
                text("SELECT tablename FROM pg_tables WHERE schemaname = current_schema()")
            ).scalars()
        )


@pytest.fixture(scope="module")
def migrated(integration_database: Database) -> Iterator[Database]:
    database = integration_database
    before = _default_schema_tables(database)
    if before & ({"alembic_version"} | set(TABLES)):
        pytest.fail(
            "Refusing to run: the test database already holds migration history or"
            " application tables. It is not a clean test database.",
            pytrace=False,
        )
    settings = Settings(_env_file=None, environment="test", database_url=TEST_DATABASE_URL)
    try:
        command.upgrade(alembic_config(settings), "head")
        yield database
    finally:
        with database.transaction() as session:
            session.execute(text(f"DROP TABLE IF EXISTS {', '.join(TABLES)}, alembic_version"))
    assert _default_schema_tables(database) == before


@pytest.fixture
def database(migrated: Database) -> Iterator[Database]:
    yield migrated
    with migrated.transaction() as session:
        session.execute(text(f"TRUNCATE {', '.join(TABLES)}"))


def _factory(database: Database, code: str = "F1") -> uuid.UUID:
    return use_cases.create_factory(database, code=code, name=f"Synthetic factory {code}").id


def _product(
    database: Database, factory_id: uuid.UUID | None = None, code: str = "P1"
) -> uuid.UUID:
    factory_id = factory_id or _factory(database)
    return use_cases.create_product(
        database, factory_id=factory_id, code=code, name=f"Synthetic product {code}"
    ).id


def _profile(
    database: Database, product_id: uuid.UUID, score: str = "30", count: int = 12
) -> use_cases.BarcodeProfileVersion:
    return use_cases.create_barcode_profile_version(
        database,
        product_id=product_id,
        min_camera_score=Decimal(score),
        expected_camera_count=count,
        barcode_format={},
    )


def _count(database: Database, table: str) -> int:
    with database.session() as session:
        return session.execute(text(f"SELECT count(*) FROM {table}")).scalar_one()


# --- Factory ---------------------------------------------------------------


def test_factory_is_stored_and_read_back(database: Database) -> None:
    created = use_cases.create_factory(database, code="F1", name="Synthetic factory")

    stored = use_cases.get_factory(database, created.id)

    assert (stored.id, stored.code, stored.name) == (created.id, "F1", "Synthetic factory")
    assert stored.created_at is not None and stored.created_at.tzinfo is not None
    assert created.created_at == stored.created_at
    assert database.engine.pool.checkedout() == 0


def test_factory_code_is_unique_and_compared_exactly(database: Database) -> None:
    _factory(database, "F1")

    with pytest.raises(use_cases.DuplicateCodeError):
        _factory(database, "F1")
    # Case and leading zeros are significant: these are three more factories.
    for code in ("f1", "F01", "F 1"):
        _factory(database, code)

    # Listed in byte order, whatever the locale of the database.
    listed = [factory.code for factory in use_cases.list_factories(database)]
    assert listed == sorted(["F1", "f1", "F01", "F 1"])


def test_missing_factory_is_reported(database: Database) -> None:
    with pytest.raises(use_cases.FactoryNotFoundError):
        use_cases.get_factory(database, uuid.uuid4())
    with pytest.raises(use_cases.FactoryNotFoundError):
        use_cases.list_products(database, uuid.uuid4())


# --- Product ---------------------------------------------------------------


def test_factory_has_several_products(database: Database) -> None:
    factory_id = _factory(database)
    for code in ("P2", "P1", "P3"):
        _product(database, factory_id, code)

    products = use_cases.list_products(database, factory_id)

    assert [p.code for p in products] == ["P1", "P2", "P3"]
    assert {p.factory_id for p in products} == {factory_id}


def test_product_code_is_unique_within_its_factory_only(database: Database) -> None:
    first, second = _factory(database, "F1"), _factory(database, "F2")
    _product(database, first, "P1")

    with pytest.raises(use_cases.DuplicateCodeError):
        _product(database, first, "P1")
    other = _product(database, second, "P1")

    assert use_cases.get_product(database, other).factory_id == second
    assert _count(database, "products") == 2


def test_product_needs_an_existing_factory(database: Database) -> None:
    with pytest.raises(use_cases.FactoryNotFoundError):
        _product(database, uuid.uuid4())
    with pytest.raises(use_cases.ProductNotFoundError):
        use_cases.get_product(database, uuid.uuid4())

    assert _count(database, "products") == 0


# --- Barcode profile versions ----------------------------------------------


def test_product_without_a_profile_has_no_default_profile(database: Database) -> None:
    product_id = _product(database)

    with pytest.raises(use_cases.BarcodeProfileNotConfiguredError):
        use_cases.get_current_barcode_profile(database, product_id)

    assert use_cases.list_barcode_profile_versions(database, product_id) == []
    assert _count(database, "barcode_profile_versions") == 0


def test_first_profile_is_version_1_and_is_in_force(database: Database) -> None:
    product_id = _product(database)

    created = _profile(database, product_id, score="45", count=7)

    current = use_cases.get_current_barcode_profile(database, product_id)
    assert current.id == created.id
    assert current.version_number == 1
    assert current.min_camera_score == Decimal("45")
    assert current.expected_camera_count == 7
    assert current.barcode_format == {}
    assert current.created_at.tzinfo is not None


def test_new_version_is_added_and_earlier_versions_stay_as_they_were(database: Database) -> None:
    product_id = _product(database)
    first = _profile(database, product_id, score="30", count=12)
    second = _profile(database, product_id, score="50", count=10)
    third = _profile(database, product_id, score="50.5", count=10)

    versions = use_cases.list_barcode_profile_versions(database, product_id)

    assert [v.version_number for v in versions] == [1, 2, 3]
    assert [v.id for v in versions] == [first.id, second.id, third.id]
    assert len({v.id for v in versions}) == 3
    assert use_cases.get_current_barcode_profile(database, product_id).id == third.id
    # Version 1 is exactly what was configured first, with its original timestamp.
    stored_first = use_cases.get_barcode_profile_version(database, product_id, 1)
    assert stored_first.id == first.id
    assert stored_first.min_camera_score == Decimal("30")
    assert stored_first.expected_camera_count == 12
    assert stored_first.created_at == first.created_at


@pytest.mark.parametrize("score", ["30", "30.50", "0", "-5", "0.0001", "99999999.9999"])
def test_threshold_is_stored_exactly_as_configured(database: Database, score: str) -> None:
    product_id = _product(database)

    _profile(database, product_id, score=score)

    stored = use_cases.get_current_barcode_profile(database, product_id).min_camera_score
    # Same digits and scale: 30 does not come back as 30.0000, 30.50 not as 30.5.
    assert str(stored) == score


def test_each_product_has_its_own_versions(database: Database) -> None:
    factory_id = _factory(database)
    low, high = _product(database, factory_id, "LOW"), _product(database, factory_id, "HIGH")
    _profile(database, low, score="30", count=8)
    _profile(database, high, score="50", count=16)
    _profile(database, high, score="55", count=16)

    assert use_cases.get_current_barcode_profile(database, low).version_number == 1
    assert use_cases.get_current_barcode_profile(database, low).min_camera_score == Decimal("30")
    assert use_cases.get_current_barcode_profile(database, high).version_number == 2
    assert use_cases.get_current_barcode_profile(database, high).min_camera_score == Decimal("55")


def test_profile_needs_an_existing_product(database: Database) -> None:
    missing = uuid.uuid4()
    with pytest.raises(use_cases.ProductNotFoundError):
        _profile(database, missing)
    with pytest.raises(use_cases.ProductNotFoundError):
        use_cases.get_current_barcode_profile(database, missing)
    with pytest.raises(use_cases.ProductNotFoundError):
        use_cases.list_barcode_profile_versions(database, missing)

    product_id = _product(database)
    _profile(database, product_id)
    with pytest.raises(use_cases.BarcodeProfileVersionNotFoundError):
        use_cases.get_barcode_profile_version(database, product_id, 2)


def test_concurrent_profile_changes_get_distinct_consecutive_versions(database: Database) -> None:
    product_id = _product(database)
    workers = 8

    with ThreadPoolExecutor(max_workers=workers) as pool:
        created = list(
            pool.map(lambda i: _profile(database, product_id, score=str(30 + i)), range(workers))
        )

    # None failed, none shares a number, none was lost.
    assert sorted(v.version_number for v in created) == list(range(1, workers + 1))
    stored = use_cases.list_barcode_profile_versions(database, product_id)
    assert [v.version_number for v in stored] == list(range(1, workers + 1))
    assert {v.id for v in stored} == {v.id for v in created}
    assert database.engine.pool.checkedout() == 0


def test_concurrent_creation_of_one_factory_code_stores_it_once(database: Database) -> None:
    def attempt(_: int) -> str:
        try:
            _factory(database, "F1")
        except use_cases.DuplicateCodeError:
            return "duplicate"
        return "created"

    with ThreadPoolExecutor(max_workers=6) as pool:
        outcomes = list(pool.map(attempt, range(6)))

    assert sorted(outcomes) == ["created"] + ["duplicate"] * 5
    assert _count(database, "factories") == 1


# --- the schema enforces the rules by itself -------------------------------

_INSERT_PROFILE = (
    "INSERT INTO barcode_profile_versions"
    " (id, product_id, version_number, min_camera_score, expected_camera_count, barcode_format)"
    " VALUES (gen_random_uuid(), :product_id, :version, {score}, {count}, {barcode_format})"
)


@pytest.mark.parametrize(
    ("score", "count", "barcode_format"),
    [
        ("NULL", "12", "'{}'::jsonb"),
        ("DEFAULT", "12", "'{}'::jsonb"),
        ("30", "NULL", "'{}'::jsonb"),
        ("30", "DEFAULT", "'{}'::jsonb"),
        ("30", "0", "'{}'::jsonb"),
        ("30", "-1", "'{}'::jsonb"),
        ("'NaN'", "12", "'{}'::jsonb"),
        ("'Infinity'", "12", "'{}'::jsonb"),
        ("'-Infinity'", "12", "'{}'::jsonb"),
        ("30", "12", "NULL"),
        ("30", "12", "DEFAULT"),
        ("30", "12", "'[]'::jsonb"),
        ("30", "12", "'null'::jsonb"),
        ("30", "12", "'\"text\"'::jsonb"),
    ],
)
def test_database_refuses_an_incomplete_or_invalid_profile(
    database: Database, score: str, count: str, barcode_format: str
) -> None:
    product_id = _product(database)
    statement = _INSERT_PROFILE.format(score=score, count=count, barcode_format=barcode_format)

    # Written straight to the table, bypassing the application's own checks.
    with pytest.raises(IntegrityError):
        with database.transaction() as session:
            session.execute(text(statement), {"product_id": product_id, "version": 1})

    assert _count(database, "barcode_profile_versions") == 0


def test_database_refuses_a_repeated_or_invalid_version_number(database: Database) -> None:
    product_id = _product(database)
    _profile(database, product_id)
    statement = _INSERT_PROFILE.format(score="30", count="12", barcode_format="'{}'::jsonb")

    for version in (1, 0, -1):
        with pytest.raises(IntegrityError):
            with database.transaction() as session:
                session.execute(text(statement), {"product_id": product_id, "version": version})

    assert _count(database, "barcode_profile_versions") == 1


def test_database_refuses_orphans_and_blank_identifiers(database: Database) -> None:
    factory_id = _factory(database)
    product_id = _product(database, factory_id)
    _profile(database, product_id)
    statements = [
        # A product of a factory that does not exist, a profile of no product.
        "INSERT INTO products (id, factory_id, code, name)"
        " VALUES (gen_random_uuid(), gen_random_uuid(), 'P9', 'Synthetic')",
        _INSERT_PROFILE.format(score="30", count="12", barcode_format="'{}'::jsonb").replace(
            ":product_id", "gen_random_uuid()"
        ).replace(":version", "1"),
        # A factory or product that still has dependants cannot be removed.
        f"DELETE FROM factories WHERE id = '{factory_id}'",
        f"DELETE FROM products WHERE id = '{product_id}'",
        # Blank or padded identifiers.
        "INSERT INTO factories (id, code, name) VALUES (gen_random_uuid(), '', 'Synthetic')",
        "INSERT INTO factories (id, code, name) VALUES (gen_random_uuid(), ' F9', 'Synthetic')",
        "INSERT INTO factories (id, code, name) VALUES (gen_random_uuid(), 'F9', '   ')",
        "INSERT INTO factories (id, code, name) VALUES (gen_random_uuid(), NULL, 'Synthetic')",
        f"INSERT INTO products (id, factory_id, code, name)"
        f" VALUES (gen_random_uuid(), '{factory_id}', 'P9 ', 'Synthetic')",
        f"INSERT INTO products (id, factory_id, code, name)"
        f" VALUES (gen_random_uuid(), NULL, 'P9', 'Synthetic')",
    ]

    for statement in statements:
        with pytest.raises(IntegrityError):
            with database.transaction() as session:
                session.execute(text(statement))

    assert (_count(database, "factories"), _count(database, "products")) == (1, 1)
    assert _count(database, "barcode_profile_versions") == 1


# --- HTTP ------------------------------------------------------------------


@pytest.fixture
def api(database: Database, make_app: Callable[..., FastAPI]) -> Iterator[TestClient]:
    with loopback_client(make_app(database_url=TEST_DATABASE_URL)) as client:
        yield client


def test_configuration_flow_over_http(api: TestClient) -> None:
    factory = api.post("/api/v1/factories", json={"code": "F1", "name": "Synthetic factory"})
    assert factory.status_code == 201
    factory_id = factory.json()["id"]
    assert set(factory.json()) == {"id", "code", "name", "created_at"}

    product = api.post(
        f"/api/v1/factories/{factory_id}/products", json={"code": "P1", "name": "Synthetic product"}
    )
    assert product.status_code == 201
    product_id = product.json()["id"]
    assert product.json()["factory_id"] == factory_id

    versions_url = f"/api/v1/products/{product_id}/barcode-profile-versions"
    current_url = f"/api/v1/products/{product_id}/barcode-profile"

    # No profile yet: an explicit error of its own, never a default profile.
    missing = api.get(current_url)
    assert missing.status_code == 404
    assert missing.json()["error_code"] == "barcode_profile_not_configured"
    assert api.get(versions_url).json() == []

    first = api.post(
        versions_url,
        json={"min_camera_score": 30, "expected_camera_count": 12, "barcode_format": {}},
    )
    second = api.post(
        versions_url,
        json={"min_camera_score": "45.50", "expected_camera_count": 10, "barcode_format": {}},
    )
    assert (first.status_code, second.status_code) == (201, 201)
    assert set(first.json()) == {
        "id",
        "product_id",
        "version_number",
        "min_camera_score",
        "expected_camera_count",
        "barcode_format",
        "created_at",
    }
    assert (first.json()["version_number"], second.json()["version_number"]) == (1, 2)
    assert (first.json()["min_camera_score"], second.json()["min_camera_score"]) == ("30", "45.50")

    current = api.get(current_url)
    assert current.status_code == 200
    assert current.json() == second.json()
    assert api.get(f"{versions_url}/1").json() == first.json()
    assert [v["version_number"] for v in api.get(versions_url).json()] == [1, 2]
    assert api.get(f"{versions_url}/3").status_code == 404

    assert api.get(f"/api/v1/factories/{factory_id}").json() == factory.json()
    assert api.get("/api/v1/factories").json() == [factory.json()]
    assert api.get(f"/api/v1/products/{product_id}").json() == product.json()
    assert api.get(f"/api/v1/factories/{factory_id}/products").json() == [product.json()]


def test_conflicts_and_missing_records_over_http(api: TestClient) -> None:
    body = {"code": "F1", "name": "Synthetic factory"}
    factory_id = api.post("/api/v1/factories", json=body).json()["id"]

    duplicate = api.post("/api/v1/factories", json=body)
    assert duplicate.status_code == 409
    assert duplicate.json()["error_code"] == "conflict"
    assert duplicate.json()["message"] == "A record with this code already exists."

    product = {"code": "P1", "name": "Synthetic product"}
    assert api.post(f"/api/v1/factories/{factory_id}/products", json=product).status_code == 201
    assert api.post(f"/api/v1/factories/{factory_id}/products", json=product).status_code == 409

    unknown = uuid.uuid4()
    profile = {"min_camera_score": 30, "expected_camera_count": 12, "barcode_format": {}}
    for response in (
        api.get(f"/api/v1/factories/{unknown}"),
        api.get(f"/api/v1/factories/{unknown}/products"),
        api.post(f"/api/v1/factories/{unknown}/products", json=product),
        api.get(f"/api/v1/products/{unknown}"),
        api.get(f"/api/v1/products/{unknown}/barcode-profile"),
        api.get(f"/api/v1/products/{unknown}/barcode-profile-versions"),
        api.post(f"/api/v1/products/{unknown}/barcode-profile-versions", json=profile),
    ):
        assert response.status_code == 404
        assert response.json()["error_code"] == "not_found"


def test_rejected_profile_request_stores_nothing(api: TestClient, database: Database) -> None:
    factory = api.post("/api/v1/factories", json={"code": "F1", "name": "Synthetic"})
    factory_id = factory.json()["id"]
    product_id = api.post(
        f"/api/v1/factories/{factory_id}/products", json={"code": "P1", "name": "Synthetic"}
    ).json()["id"]
    url = f"/api/v1/products/{product_id}/barcode-profile-versions"

    for body in (
        {"expected_camera_count": 12, "barcode_format": {}},
        {"min_camera_score": 30, "barcode_format": {}},
        {"min_camera_score": 30, "expected_camera_count": 12},
        {"min_camera_score": 30, "expected_camera_count": 0, "barcode_format": {}},
        {"min_camera_score": 30, "expected_camera_count": 12, "barcode_format": {"length": 12}},
    ):
        assert api.post(url, json=body).status_code == 422

    assert _count(database, "barcode_profile_versions") == 0
    assert api.get(f"/api/v1/products/{product_id}/barcode-profile").status_code == 404
