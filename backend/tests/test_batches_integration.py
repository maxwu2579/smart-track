"""Batch records and Batch/Product associations against the real PostgreSQL test database.

Skipped unless STV2_TEST_DATABASE_URL is set. The database is reached only
through the guarded fixtures in tests/conftest.py, which refuse anything but the
dedicated local test database, apply every migration once for this module, empty
the application tables after each test and remove the schema at the end.
Synthetic data only.
"""

import uuid
from collections.abc import Callable, Iterator
from concurrent.futures import ThreadPoolExecutor
from decimal import Decimal

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient
from sqlalchemy import text
from sqlalchemy.exc import IntegrityError

from app.application import batches as use_cases
from app.application import product_configuration as configuration
from app.infrastructure.database import Database
from tests.conftest import loopback_client
from tests.database_support import TEST_DATABASE_URL

pytestmark = pytest.mark.skipif(
    not TEST_DATABASE_URL,
    reason="PostgreSQL integration not verified: STV2_TEST_DATABASE_URL is not set",
)


@pytest.fixture
def database(clean_database: Database) -> Database:
    return clean_database


def _factory(database: Database, code: str = "F1") -> uuid.UUID:
    return configuration.create_factory(database, code=code, name=f"Synthetic factory {code}").id


def _product(database: Database, factory_id: uuid.UUID, code: str = "P1") -> uuid.UUID:
    return configuration.create_product(
        database, factory_id=factory_id, code=code, name=f"Synthetic product {code}"
    ).id


def _batch(database: Database, factory_id: uuid.UUID, code: str = "B1") -> uuid.UUID:
    return use_cases.create_batch(database, factory_id=factory_id, code=code).id


def _profile(database: Database, product_id: uuid.UUID, score: str, count: int) -> uuid.UUID:
    return configuration.create_barcode_profile_version(
        database,
        product_id=product_id,
        min_camera_score=Decimal(score),
        expected_camera_count=count,
        barcode_format={},
    ).id


def _count(database: Database, table: str) -> int:
    with database.session() as session:
        return session.execute(text(f"SELECT count(*) FROM {table}")).scalar_one()


# --- Batch -----------------------------------------------------------------


def test_batch_is_stored_and_read_back(database: Database) -> None:
    factory_id = _factory(database)

    created = use_cases.create_batch(database, factory_id=factory_id, code="B-2026-001")

    stored = use_cases.get_batch(database, created.id)
    assert (stored.id, stored.factory_id, stored.code) == (created.id, factory_id, "B-2026-001")
    assert stored.created_at is not None and stored.created_at.tzinfo is not None
    assert created.created_at == stored.created_at
    assert database.engine.pool.checkedout() == 0


def test_factory_has_several_batches_listed_in_byte_order(database: Database) -> None:
    factory_id, other = _factory(database, "F1"), _factory(database, "F2")
    for code in ("B2", "b1", "B10", "B1"):
        _batch(database, factory_id, code)
    _batch(database, other, "OTHER")

    batches = use_cases.list_batches(database, factory_id)

    assert [batch.code for batch in batches] == sorted(["B2", "b1", "B10", "B1"])
    assert {batch.factory_id for batch in batches} == {factory_id}
    assert [batch.code for batch in use_cases.list_batches(database, other)] == ["OTHER"]


def test_batch_code_is_unique_within_its_factory_only(database: Database) -> None:
    first, second = _factory(database, "F1"), _factory(database, "F2")
    _batch(database, first, "B1")

    with pytest.raises(configuration.DuplicateCodeError):
        _batch(database, first, "B1")
    # Compared exactly, so these are different Batches of the same Factory.
    _batch(database, first, "b1")
    _batch(database, first, "B01")
    # The same code in another Factory is another Batch.
    _batch(database, second, "B1")

    assert _count(database, "batches") == 4


def test_batch_needs_an_existing_factory(database: Database) -> None:
    with pytest.raises(configuration.FactoryNotFoundError):
        _batch(database, uuid.uuid4())
    with pytest.raises(configuration.FactoryNotFoundError):
        use_cases.list_batches(database, uuid.uuid4())
    with pytest.raises(use_cases.BatchNotFoundError):
        use_cases.get_batch(database, uuid.uuid4())

    assert _count(database, "batches") == 0


def test_new_batch_has_no_products(database: Database) -> None:
    factory_id = _factory(database)
    _product(database, factory_id)

    batch_id = _batch(database, factory_id)

    # Creating a Batch associates nothing with it.
    assert use_cases.list_batch_products(database, batch_id) == []
    assert _count(database, "batch_products") == 0


# --- Batch / Product association -------------------------------------------


def test_batch_contains_several_products(database: Database) -> None:
    factory_id = _factory(database)
    batch_id = _batch(database, factory_id)
    products = {code: _product(database, factory_id, code) for code in ("P2", "P1", "P3")}
    unrelated = _product(database, factory_id, "P9")

    for product_id in products.values():
        association, created = use_cases.add_product_to_batch(
            database, batch_id=batch_id, product_id=product_id
        )
        assert created
        assert (association.batch_id, association.product_id) == (batch_id, product_id)
        assert association.factory_id == factory_id
        assert association.created_at.tzinfo is not None

    listed = use_cases.list_batch_products(database, batch_id)
    assert [product.code for product in listed] == ["P1", "P2", "P3"]
    assert unrelated not in {product.id for product in listed}


def test_product_participates_in_several_batches(database: Database) -> None:
    factory_id = _factory(database)
    product_id = _product(database, factory_id)
    batches = [_batch(database, factory_id, code) for code in ("B1", "B2", "B3")]
    _batch(database, factory_id, "B9")

    for batch_id in batches:
        use_cases.add_product_to_batch(database, batch_id=batch_id, product_id=product_id)

    listed = use_cases.list_product_batches(database, product_id)
    assert [batch.code for batch in listed] == ["B1", "B2", "B3"]
    assert _count(database, "batch_products") == 3


def test_adding_the_same_product_again_changes_nothing(database: Database) -> None:
    factory_id = _factory(database)
    batch_id, product_id = _batch(database, factory_id), _product(database, factory_id)
    first, created_first = use_cases.add_product_to_batch(
        database, batch_id=batch_id, product_id=product_id
    )

    second, created_second = use_cases.add_product_to_batch(
        database, batch_id=batch_id, product_id=product_id
    )

    assert (created_first, created_second) == (True, False)
    assert second.created_at == first.created_at
    assert _count(database, "batch_products") == 1


def test_products_in_a_batch_keep_their_own_profiles(database: Database) -> None:
    factory_id = _factory(database)
    batch_id = _batch(database, factory_id)
    low, high = _product(database, factory_id, "LOW"), _product(database, factory_id, "HIGH")
    low_profile = _profile(database, low, "30", 8)
    _profile(database, high, "50", 16)
    for product_id in (low, high):
        use_cases.add_product_to_batch(database, batch_id=batch_id, product_id=product_id)

    # A new profile version after the association: the Batch refers to the
    # Product, never to a profile version, so nothing about the Batch changes.
    high_profile = _profile(database, high, "55", 16)

    assert {p.id for p in use_cases.list_batch_products(database, batch_id)} == {low, high}
    assert configuration.get_current_barcode_profile(database, low).id == low_profile
    current_high = configuration.get_current_barcode_profile(database, high)
    assert (current_high.id, current_high.version_number) == (high_profile, 2)
    assert current_high.min_camera_score == Decimal("55")
    current_low = configuration.get_current_barcode_profile(database, low)
    assert current_low.min_camera_score == Decimal("30")


def test_product_without_a_profile_can_be_associated(database: Database) -> None:
    # The association says nothing about readiness to scan. A Product without a
    # profile still has no default limits afterwards.
    factory_id = _factory(database)
    batch_id, product_id = _batch(database, factory_id), _product(database, factory_id)

    use_cases.add_product_to_batch(database, batch_id=batch_id, product_id=product_id)

    with pytest.raises(configuration.BarcodeProfileNotConfiguredError):
        configuration.get_current_barcode_profile(database, product_id)


def test_product_of_another_factory_cannot_be_associated(database: Database) -> None:
    first, second = _factory(database, "F1"), _factory(database, "F2")
    batch_id = _batch(database, first)
    foreign_product = _product(database, second)

    with pytest.raises(use_cases.ProductFactoryMismatchError):
        use_cases.add_product_to_batch(database, batch_id=batch_id, product_id=foreign_product)

    assert _count(database, "batch_products") == 0
    assert use_cases.list_product_batches(database, foreign_product) == []


def test_association_needs_an_existing_batch_and_product(database: Database) -> None:
    factory_id = _factory(database)
    batch_id, product_id = _batch(database, factory_id), _product(database, factory_id)

    with pytest.raises(use_cases.BatchNotFoundError):
        use_cases.add_product_to_batch(database, batch_id=uuid.uuid4(), product_id=product_id)
    with pytest.raises(configuration.ProductNotFoundError):
        use_cases.add_product_to_batch(database, batch_id=batch_id, product_id=uuid.uuid4())
    with pytest.raises(use_cases.BatchNotFoundError):
        use_cases.list_batch_products(database, uuid.uuid4())
    with pytest.raises(configuration.ProductNotFoundError):
        use_cases.list_product_batches(database, uuid.uuid4())

    assert _count(database, "batch_products") == 0


# --- concurrency -----------------------------------------------------------


def test_concurrent_creation_of_one_batch_code_stores_it_once(database: Database) -> None:
    factory_id = _factory(database)

    def attempt(_: int) -> str:
        try:
            _batch(database, factory_id, "B1")
        except configuration.DuplicateCodeError:
            return "duplicate"
        return "created"

    with ThreadPoolExecutor(max_workers=6) as pool:
        outcomes = list(pool.map(attempt, range(6)))

    assert sorted(outcomes) == ["created"] + ["duplicate"] * 5
    assert _count(database, "batches") == 1
    assert database.engine.pool.checkedout() == 0


def test_concurrent_creation_of_different_batches_stores_them_all(database: Database) -> None:
    factory_id = _factory(database)

    with ThreadPoolExecutor(max_workers=8) as pool:
        created = list(pool.map(lambda i: _batch(database, factory_id, f"B{i}"), range(8)))

    assert len(set(created)) == 8
    assert len(use_cases.list_batches(database, factory_id)) == 8


def test_concurrent_association_of_one_pair_stores_it_once_without_errors(
    database: Database,
) -> None:
    factory_id = _factory(database)
    batch_id, product_id = _batch(database, factory_id), _product(database, factory_id)

    def attempt(_: int) -> bool:
        return use_cases.add_product_to_batch(database, batch_id=batch_id, product_id=product_id)[1]

    with ThreadPoolExecutor(max_workers=8) as pool:
        created = list(pool.map(attempt, range(8)))

    # Exactly one call created it; the others found it; none failed.
    assert sorted(created) == [False] * 7 + [True]
    assert _count(database, "batch_products") == 1
    assert database.engine.pool.checkedout() == 0


def test_concurrent_association_of_many_products_stores_them_all(database: Database) -> None:
    factory_id = _factory(database)
    batch_id = _batch(database, factory_id)
    products = [_product(database, factory_id, f"P{i}") for i in range(8)]

    with ThreadPoolExecutor(max_workers=8) as pool:
        results = list(
            pool.map(
                lambda product_id: use_cases.add_product_to_batch(
                    database, batch_id=batch_id, product_id=product_id
                )[1],
                products,
            )
        )

    assert results == [True] * 8
    assert {p.id for p in use_cases.list_batch_products(database, batch_id)} == set(products)


# --- rollback --------------------------------------------------------------


def test_failed_transaction_leaves_no_batch_and_no_association(database: Database) -> None:
    factory_id = _factory(database)
    product_id = _product(database, factory_id)
    batch_id = _batch(database, factory_id, "KEPT")

    # A Batch and an association written in one transaction that then fails.
    with pytest.raises(RuntimeError):
        with database.transaction() as session:
            session.execute(
                text(
                    "INSERT INTO batches (id, factory_id, code)"
                    " VALUES (gen_random_uuid(), :factory_id, 'LOST')"
                ),
                {"factory_id": factory_id},
            )
            session.execute(
                text(
                    "INSERT INTO batch_products (batch_id, product_id, factory_id)"
                    " VALUES (:batch_id, :product_id, :factory_id)"
                ),
                {"batch_id": batch_id, "product_id": product_id, "factory_id": factory_id},
            )
            raise RuntimeError("synthetic")

    assert [batch.code for batch in use_cases.list_batches(database, factory_id)] == ["KEPT"]
    assert _count(database, "batch_products") == 0
    assert database.engine.pool.checkedout() == 0


# --- the schema enforces the relationships by itself -----------------------


def test_database_refuses_invalid_batches_and_associations(database: Database) -> None:
    first, second = _factory(database, "F1"), _factory(database, "F2")
    batch_id = _batch(database, first)
    own_product = _product(database, first, "OWN")
    foreign_product = _product(database, second, "FOREIGN")
    use_cases.add_product_to_batch(database, batch_id=batch_id, product_id=own_product)

    def link(batch: object, product: object, factory: object) -> str:
        return (
            "INSERT INTO batch_products (batch_id, product_id, factory_id)"
            f" VALUES ('{batch}', '{product}', '{factory}')"
        )

    statements = [
        # Batches: no Factory, an unknown Factory, a blank, padded or repeated code.
        "INSERT INTO batches (id, factory_id, code) VALUES (gen_random_uuid(), NULL, 'B9')",
        "INSERT INTO batches (id, factory_id, code)"
        " VALUES (gen_random_uuid(), gen_random_uuid(), 'B9')",
        f"INSERT INTO batches (id, factory_id, code) VALUES (gen_random_uuid(), '{first}', '')",
        f"INSERT INTO batches (id, factory_id, code) VALUES (gen_random_uuid(), '{first}', ' B9')",
        f"INSERT INTO batches (id, factory_id, code) VALUES (gen_random_uuid(), '{first}', NULL)",
        f"INSERT INTO batches (id, factory_id, code) VALUES (gen_random_uuid(), '{first}', 'B1')",
        # Associations: a Product of another Factory, under either Factory's name.
        link(batch_id, foreign_product, first),
        link(batch_id, foreign_product, second),
        # An unknown Batch or Product, and the same pair twice.
        link(uuid.uuid4(), own_product, first),
        link(batch_id, uuid.uuid4(), first),
        link(batch_id, own_product, first),
        # Anything still referred to cannot be removed.
        f"DELETE FROM batches WHERE id = '{batch_id}'",
        f"DELETE FROM products WHERE id = '{own_product}'",
        f"DELETE FROM factories WHERE id = '{first}'",
        # Nor can a Batch or Product be moved to another Factory under its association.
        f"UPDATE batches SET factory_id = '{second}' WHERE id = '{batch_id}'",
        f"UPDATE products SET factory_id = '{second}' WHERE id = '{own_product}'",
    ]

    for statement in statements:
        with pytest.raises(IntegrityError):
            with database.transaction() as session:
                session.execute(text(statement))

    assert (_count(database, "batches"), _count(database, "batch_products")) == (1, 1)
    assert (_count(database, "factories"), _count(database, "products")) == (2, 2)


def test_batch_tables_have_no_barcode_or_duplicate_columns(database: Database) -> None:
    # Barcode uniqueness is database-wide and belongs to a later increment; a
    # Batch scopes nothing.
    with database.session() as session:
        columns = set(
            session.execute(
                text(
                    "SELECT table_name || '.' || column_name FROM information_schema.columns"
                    " WHERE table_schema = current_schema()"
                    " AND table_name IN ('batches', 'batch_products')"
                )
            ).scalars()
        )

    assert columns == {
        "batches.id",
        "batches.factory_id",
        "batches.code",
        "batches.created_at",
        "batch_products.batch_id",
        "batch_products.product_id",
        "batch_products.factory_id",
        "batch_products.created_at",
    }


# --- HTTP ------------------------------------------------------------------


@pytest.fixture
def api(database: Database, make_app: Callable[..., FastAPI]) -> Iterator[TestClient]:
    with loopback_client(make_app(database_url=TEST_DATABASE_URL)) as client:
        yield client


def _post(api: TestClient, path: str, body: dict[str, object]) -> str:
    response = api.post(path, json=body)
    assert response.status_code == 201
    return response.json()["id"]


def test_batch_flow_over_http(api: TestClient) -> None:
    factory_id = _post(api, "/api/v1/factories", {"code": "F1", "name": "Synthetic factory"})
    products_url = f"/api/v1/factories/{factory_id}/products"
    first_product = _post(api, products_url, {"code": "P1", "name": "Synthetic product 1"})
    second_product = _post(api, products_url, {"code": "P2", "name": "Synthetic product 2"})
    batches_url = f"/api/v1/factories/{factory_id}/batches"

    assert api.get(batches_url).json() == []
    batch = api.post(batches_url, json={"code": "B-2026-001"})
    assert batch.status_code == 201
    assert set(batch.json()) == {"id", "factory_id", "code", "created_at"}
    assert (batch.json()["factory_id"], batch.json()["code"]) == (factory_id, "B-2026-001")
    batch_id = batch.json()["id"]
    second_batch = _post(api, batches_url, {"code": "B-2026-002"})

    assert api.get(f"/api/v1/batches/{batch_id}").json() == batch.json()
    assert [b["code"] for b in api.get(batches_url).json()] == ["B-2026-001", "B-2026-002"]
    assert api.get(f"/api/v1/batches/{batch_id}/products").json() == []

    # 201 when the association is new, 200 with the same body when repeated.
    created = api.put(f"/api/v1/batches/{batch_id}/products/{first_product}")
    repeated = api.put(f"/api/v1/batches/{batch_id}/products/{first_product}")
    assert (created.status_code, repeated.status_code) == (201, 200)
    assert set(created.json()) == {"batch_id", "product_id", "created_at"}
    assert repeated.json() == created.json()
    assert api.put(f"/api/v1/batches/{batch_id}/products/{second_product}").status_code == 201
    assert api.put(f"/api/v1/batches/{second_batch}/products/{first_product}").status_code == 201

    in_batch = api.get(f"/api/v1/batches/{batch_id}/products").json()
    assert [product["id"] for product in in_batch] == [first_product, second_product]
    assert set(in_batch[0]) == {"id", "factory_id", "code", "name", "created_at"}
    of_product = api.get(f"/api/v1/products/{first_product}/batches").json()
    assert [b["id"] for b in of_product] == [batch_id, second_batch]
    assert [b["id"] for b in api.get(f"/api/v1/products/{second_product}/batches").json()] == [
        batch_id
    ]


def test_conflicts_and_missing_records_over_http(api: TestClient) -> None:
    first = _post(api, "/api/v1/factories", {"code": "F1", "name": "Synthetic factory 1"})
    second = _post(api, "/api/v1/factories", {"code": "F2", "name": "Synthetic factory 2"})
    batch_id = _post(api, f"/api/v1/factories/{first}/batches", {"code": "B1"})
    foreign_product = _post(
        api, f"/api/v1/factories/{second}/products", {"code": "P1", "name": "Synthetic"}
    )

    duplicate = api.post(f"/api/v1/factories/{first}/batches", json={"code": "B1"})
    assert duplicate.status_code == 409
    assert duplicate.json()["error_code"] == "conflict"
    assert api.post(f"/api/v1/factories/{second}/batches", json={"code": "B1"}).status_code == 201

    mismatch = api.put(f"/api/v1/batches/{batch_id}/products/{foreign_product}")
    assert mismatch.status_code == 409
    assert mismatch.json()["error_code"] == "product_factory_mismatch"
    assert api.get(f"/api/v1/batches/{batch_id}/products").json() == []

    unknown = uuid.uuid4()
    for response in (
        api.get(f"/api/v1/factories/{unknown}/batches"),
        api.post(f"/api/v1/factories/{unknown}/batches", json={"code": "B1"}),
        api.get(f"/api/v1/batches/{unknown}"),
        api.get(f"/api/v1/batches/{unknown}/products"),
        api.put(f"/api/v1/batches/{unknown}/products/{foreign_product}"),
        api.put(f"/api/v1/batches/{batch_id}/products/{unknown}"),
        api.get(f"/api/v1/products/{unknown}/batches"),
    ):
        assert response.status_code == 404
        assert response.json()["error_code"] == "not_found"


def test_rejected_batch_request_stores_nothing(api: TestClient, database: Database) -> None:
    factory_id = _post(api, "/api/v1/factories", {"code": "F1", "name": "Synthetic factory"})
    url = f"/api/v1/factories/{factory_id}/batches"

    for body in ({}, {"code": ""}, {"code": " B1"}, {"code": "B1", "status": "open"}):
        assert api.post(url, json=body).status_code == 422

    assert _count(database, "batches") == 0
