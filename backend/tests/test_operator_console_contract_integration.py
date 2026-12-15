"""What the Phase 1.1F operator screens need from the backend, over HTTP (Gate A).

Verification only: every call here is to an endpoint that existed before Phase
1.1F. Nothing is added to the application for these tests. They walk the calls
the three WinForms areas will make (Product Profiles, Batches, Production
Console) against the real PostgreSQL test database, and record the facts the
client relies on: field names, status codes, ordering, and what is not there.

Skipped unless STV2_TEST_DATABASE_URL is set. Synthetic data only.
"""

import uuid
from collections.abc import Callable, Iterator

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient
from sqlalchemy import text

from app.infrastructure.database import Database
from tests.conftest import loopback_client
from tests.database_support import TEST_DATABASE_URL

pytestmark = pytest.mark.skipif(
    not TEST_DATABASE_URL,
    reason="PostgreSQL integration not verified: STV2_TEST_DATABASE_URL is not set",
)

API = "/api/v1"
FAKE = f"{API}/internal/fake"
EVENTS = f"{FAKE}/scan-events"


@pytest.fixture
def api(clean_database: Database, make_app: Callable[..., FastAPI]) -> Iterator[TestClient]:
    app = make_app(database_url=TEST_DATABASE_URL, internal_fake_scan_enabled=True)
    with loopback_client(app) as client:
        yield client


def _created(api: TestClient, path: str, body: dict[str, object]) -> dict[str, object]:
    response = api.post(f"{API}{path}", json=body)
    assert response.status_code == 201, response.text
    return response.json()


def _profile(api: TestClient, product_id: object, score: object, count: int) -> dict[str, object]:
    return _created(
        api,
        f"/products/{product_id}/barcode-profile-versions",
        {"min_camera_score": score, "expected_camera_count": count, "barcode_format": {}},
    )


def _scan(
    api: TestClient, product_id: object, batch_id: object, barcode: str, score: float, count: int
) -> tuple[int, dict[str, object], dict[str, object]]:
    body = {
        "source_event_id": str(uuid.uuid4()),
        "product_id": str(product_id),
        "batch_id": None if batch_id is None else str(batch_id),
        "barcode": barcode,
        "camera_score": score,
        "camera_count": count,
        "captured_at": "2026-01-02T03:04:05.123456Z",
    }
    response = api.post(EVENTS, json=body)
    return response.status_code, response.json(), body


def test_factory_selector_lists_factories_by_code_and_none_is_an_empty_list(
    api: TestClient,
) -> None:
    empty = api.get(f"{API}/factories")
    second = _created(api, "/factories", {"code": "F2", "name": "Synthetic factory 2"})
    first = _created(api, "/factories", {"code": "F1", "name": "Synthetic factory 1"})
    listed = api.get(f"{API}/factories")

    # No Factory is an empty list, not an error: the selector shows "none exist".
    assert (empty.status_code, empty.json()) == (200, [])
    assert [factory["code"] for factory in listed.json()] == ["F1", "F2"]
    assert set(listed.json()[0]) == {"id", "code", "name", "created_at"}
    assert listed.json()[0]["id"] == first["id"] and listed.json()[1]["id"] == second["id"]


def test_product_profiles_screen_lists_products_limits_and_read_only_history(
    api: TestClient,
) -> None:
    factory = _created(api, "/factories", {"code": "F1", "name": "Synthetic factory 1"})
    other = _created(api, "/factories", {"code": "F2", "name": "Synthetic factory 2"})
    product = _created(
        api, f"/factories/{factory['id']}/products", {"code": "P-B", "name": "Synthetic B"}
    )
    bare = _created(
        api, f"/factories/{factory['id']}/products", {"code": "P-A", "name": "Synthetic A"}
    )
    _created(api, f"/factories/{other['id']}/products", {"code": "P-B", "name": "Elsewhere"})

    listed = api.get(f"{API}/factories/{factory['id']}/products")
    no_profile = api.get(f"{API}/products/{bare['id']}/barcode-profile")
    no_history = api.get(f"{API}/products/{bare['id']}/barcode-profile-versions")
    version_1 = _profile(api, product["id"], 50, 12)
    version_2 = _profile(api, product["id"], "62.5", 10)
    current = api.get(f"{API}/products/{product['id']}/barcode-profile")
    history = api.get(f"{API}/products/{product['id']}/barcode-profile-versions")
    duplicate = api.post(
        f"{API}/factories/{factory['id']}/products", json={"code": "P-B", "name": "Again"}
    )

    # Only the selected Factory's Products, ordered by code. The list carries no
    # limits: the screen reads each Product's current profile separately.
    assert [item["code"] for item in listed.json()] == ["P-A", "P-B"]
    assert set(listed.json()[0]) == {"id", "factory_id", "code", "name", "created_at"}
    # A Product without a profile is told apart from a missing Product by its error code.
    assert (no_profile.status_code, no_profile.json()["error_code"]) == (
        404,
        "barcode_profile_not_configured",
    )
    assert (no_history.status_code, no_history.json()) == (200, [])
    # Saving limits appends a version; the earlier one is returned unchanged.
    assert (version_1["version_number"], version_2["version_number"]) == (1, 2)
    assert current.json()["id"] == version_2["id"]
    assert (current.json()["min_camera_score"], current.json()["expected_camera_count"]) == (
        "62.5",
        10,
    )
    assert [
        (item["version_number"], item["min_camera_score"], item["expected_camera_count"])
        for item in history.json()
    ] == [(1, "50", 12), (2, "62.5", 10)]
    assert history.json()[0] == version_1
    assert duplicate.status_code == 409


def test_limits_are_validated_by_the_backend_and_no_endpoint_changes_a_version(
    api: TestClient,
) -> None:
    factory = _created(api, "/factories", {"code": "F1", "name": "Synthetic factory 1"})
    product = _created(
        api, f"/factories/{factory['id']}/products", {"code": "P1", "name": "Synthetic"}
    )
    versions = f"{API}/products/{product['id']}/barcode-profile-versions"
    _profile(api, product["id"], 50, 12)

    refused = [
        api.post(versions, json=body)
        for body in (
            {"min_camera_score": 50, "expected_camera_count": 0, "barcode_format": {}},
            {"min_camera_score": 50, "expected_camera_count": 12.5, "barcode_format": {}},
            {"min_camera_score": "abc", "expected_camera_count": 12, "barcode_format": {}},
            {"min_camera_score": "1.23456", "expected_camera_count": 12, "barcode_format": {}},
            {"min_camera_score": 50, "barcode_format": {}},
            {"expected_camera_count": 12, "barcode_format": {}},
        )
    ]
    changes = [
        api.put(f"{versions}/1", json={"min_camera_score": 1}),
        api.patch(f"{versions}/1", json={"min_camera_score": 1}),
        api.delete(f"{versions}/1"),
        api.put(f"{API}/products/{product['id']}", json={"name": "Renamed"}),
        api.delete(f"{API}/products/{product['id']}"),
    ]
    history = api.get(versions)

    # The client shows these refusals; it holds no threshold rule of its own.
    assert [response.status_code for response in refused] == [422] * 6
    assert all(response.json()["details"] for response in refused)
    # History cannot be mutated: there is nothing to call.
    assert all(response.status_code in (404, 405) for response in changes)
    assert [(item["version_number"], item["min_camera_score"]) for item in history.json()] == [
        (1, "50")
    ]


def test_batches_screen_creates_and_lists_batches_without_any_lock_or_status(
    api: TestClient, clean_database: Database
) -> None:
    factory = _created(api, "/factories", {"code": "F1", "name": "Synthetic factory 1"})
    other = _created(api, "/factories", {"code": "F2", "name": "Synthetic factory 2"})
    empty = api.get(f"{API}/factories/{factory['id']}/batches")
    _created(api, f"/factories/{factory['id']}/batches", {"code": "B-2"})
    batch = _created(api, f"/factories/{factory['id']}/batches", {"code": "B-1"})
    _created(api, f"/factories/{other['id']}/batches", {"code": "B-1"})
    listed = api.get(f"{API}/factories/{factory['id']}/batches")
    duplicate = api.post(f"{API}/factories/{factory['id']}/batches", json={"code": "B-1"})
    with_status = api.post(
        f"{API}/factories/{factory['id']}/batches", json={"code": "B-3", "status": "LOCKED"}
    )
    changes = [
        api.post(f"{API}/batches/{batch['id']}/lock"),
        api.put(f"{API}/batches/{batch['id']}", json={"status": "LOCKED"}),
        api.patch(f"{API}/batches/{batch['id']}", json={"status": "LOCKED"}),
        api.delete(f"{API}/batches/{batch['id']}"),
    ]
    with clean_database.session() as session:
        columns = set(
            session.execute(
                text(
                    "SELECT column_name FROM information_schema.columns"
                    " WHERE table_schema = current_schema() AND table_name = 'batches'"
                )
            ).scalars()
        )

    assert (empty.status_code, empty.json()) == (200, [])
    assert [item["code"] for item in listed.json()] == ["B-1", "B-2"]
    assert set(listed.json()[0]) == {"id", "factory_id", "code", "created_at"}
    assert duplicate.status_code == 409
    # A Batch has no lock and no status in the backend: the Console's lock is local.
    assert with_status.status_code == 422
    assert all(response.status_code in (404, 405) for response in changes)
    assert columns == {"id", "factory_id", "code", "created_at"}


def test_console_start_sequence_association_scans_and_changed_limits(
    api: TestClient, clean_database: Database
) -> None:
    factory = _created(api, "/factories", {"code": "F1", "name": "Synthetic factory 1"})
    product = _created(
        api, f"/factories/{factory['id']}/products", {"code": "P1", "name": "Synthetic 1"}
    )
    second = _created(
        api, f"/factories/{factory['id']}/products", {"code": "P2", "name": "Synthetic 2"}
    )
    batch = _created(api, f"/factories/{factory['id']}/batches", {"code": "B1"})
    shown = _profile(api, product["id"], 50, 12)
    _profile(api, second["id"], 80, 8)
    association = f"{API}/batches/{batch['id']}/products"

    # Start Production: the association is created, and verifying it again is harmless.
    created = api.put(f"{association}/{product['id']}")
    verified = api.put(f"{association}/{product['id']}")
    # Scans under the active context. Many scans: the Batch refuses none of them.
    scans = [
        _scan(api, product["id"], batch["id"], f"SYN-CON-{i}", 90, 12) for i in range(5)
    ]
    low = _scan(api, product["id"], batch["id"], "SYN-CON-LOW", 49.99, 12)
    no_read = _scan(api, product["id"], batch["id"], "", 0, 0)
    # Stop, another Product, Start: the same Batch continues.
    api.put(f"{association}/{second['id']}")
    other = _scan(api, second["id"], batch["id"], "SYN-CON-OTHER", 80, 8)
    again = _scan(api, product["id"], batch["id"], "SYN-CON-0", 90, 12)
    # New limits are saved while the Console still displays the old ones.
    newer = _profile(api, product["id"], 95, 12)
    after = _scan(api, product["id"], batch["id"], "SYN-CON-AFTER", 90, 12)
    replay = api.post(EVENTS, json=scans[0][2])
    members = api.get(association)
    of_product = api.get(f"{API}/products/{product['id']}/batches")
    with clean_database.session() as session:
        stored = session.execute(
            text(
                "SELECT product_id::text, batch_id::text, count(*) FROM event_receipts"
                " GROUP BY product_id, batch_id"
            )
        ).all()

    assert (created.status_code, verified.status_code) == (201, 200)
    assert set(created.json()) == {"batch_id", "product_id", "created_at"}
    assert all(status == 201 and answer["result"] == "PASS" for status, answer, _ in scans)
    # Every answer names the Product, the Batch, the version and the limits that
    # were applied: what the Console compares with what it displays.
    for _, answer, body in scans:
        assert (answer["product_id"], answer["batch_id"]) == (body["product_id"], body["batch_id"])
        assert answer["profile_version_id"] == shown["id"]
        assert (answer["min_camera_score"], answer["expected_camera_count"]) == ("50", 12)
    assert (low[1]["result"], low[1]["reasons"]) == ("RED", ["LOW_SCORE"])
    assert no_read[1]["result"] == "NO_READ"
    assert (no_read[1]["reject_request"]["barcode"], no_read[1]["reject_request"]["state"]) == ("", "PENDING")
    assert (other[1]["result"], other[1]["min_camera_score"], other[1]["expected_camera_count"]) == (
        "PASS",
        "80",
        8,
    )
    assert (again[1]["result"], again[1]["reasons"]) == ("RED", ["DUPLICATE"])
    # The backend decides which version applies: the answer shows the mismatch
    # with the displayed limits, and the Score is not reinterpreted by anyone else.
    assert after[1]["profile_version_id"] == newer["id"] != shown["id"]
    assert (after[1]["min_camera_score"], after[1]["reasons"]) == ("95", ["LOW_SCORE"])
    # An earlier event keeps its Product, Batch, version and decision.
    assert replay.status_code == 200
    assert replay.json() == {**scans[0][1], "replayed": True}
    assert [item["code"] for item in members.json()] == ["P1", "P2"]
    assert [item["code"] for item in of_product.json()] == ["B1"]
    assert sorted(stored) == sorted(
        [(product["id"], batch["id"], 9), (second["id"], batch["id"], 1)]
    )


def test_context_refusals_and_what_the_backend_does_not_require(api: TestClient) -> None:
    factory = _created(api, "/factories", {"code": "F1", "name": "Synthetic factory 1"})
    other = _created(api, "/factories", {"code": "F2", "name": "Synthetic factory 2"})
    product = _created(
        api, f"/factories/{factory['id']}/products", {"code": "P1", "name": "Synthetic 1"}
    )
    bare = _created(
        api, f"/factories/{factory['id']}/products", {"code": "P0", "name": "No profile"}
    )
    batch = _created(api, f"/factories/{factory['id']}/batches", {"code": "B1"})
    foreign = _created(api, f"/factories/{other['id']}/batches", {"code": "B1"})
    _profile(api, product["id"], 50, 12)

    # U2: the Console requires a Batch; the internal Fake API still does not.
    without_batch = _scan(api, product["id"], None, "SYN-NO-BATCH", 90, 12)
    # The association is not a whitelist: a scan does not need it and does not create it.
    unassociated = _scan(api, product["id"], batch["id"], "SYN-UNASSOCIATED", 90, 12)
    members = api.get(f"{API}/batches/{batch['id']}/products")
    # What the Console must never send, and what happens if it did.
    wrong_factory_scan = _scan(api, product["id"], foreign["id"], "SYN-X", 90, 12)
    wrong_factory_association = api.put(f"{API}/batches/{foreign['id']}/products/{product['id']}")
    no_profile = _scan(api, bare["id"], batch["id"], "SYN-X", 90, 12)
    unknown_batch = _scan(api, product["id"], uuid.uuid4(), "SYN-X", 90, 12)
    unknown_product = _scan(api, uuid.uuid4(), batch["id"], "SYN-X", 90, 12)
    later = _scan(api, product["id"], batch["id"], "SYN-X", 90, 12)

    assert (without_batch[0], without_batch[1]["result"], without_batch[1]["batch_id"]) == (
        201,
        "PASS",
        None,
    )
    assert (unassociated[0], unassociated[1]["result"]) == (201, "PASS")
    assert members.json() == []
    assert (wrong_factory_scan[0], wrong_factory_scan[1]["error_code"]) == (
        409,
        "product_factory_mismatch",
    )
    assert (wrong_factory_association.status_code, wrong_factory_association.json()["error_code"]) == (
        409,
        "product_factory_mismatch",
    )
    assert (no_profile[0], no_profile[1]["error_code"]) == (409, "product_context_not_usable")
    assert unknown_batch[0] == unknown_product[0] == 404
    # None of the refusals recorded anything: the Barcode is still a first occurrence.
    assert (later[0], later[1]["result"], later[1]["barcode_claim"]) == (
        201,
        "PASS",
        "FIRST_OCCURRENCE",
    )


def test_configuration_endpoints_are_not_served_without_a_station_in_production(
    make_app: Callable[..., FastAPI],
) -> None:
    # Since the login step the configuration API is mounted in production, behind the station
    # credential (no user sessions in this edition). Without a database nothing
    # can be verified, so nothing is served.
    app = make_app(environment="production", installation_id="synthetic-install-01")
    with loopback_client(app) as client:
        statuses = [
            client.get(f"{API}/factories").status_code,
            client.get(f"{API}/factories/{uuid.uuid4()}/products").status_code,
            client.get(f"{API}/factories/{uuid.uuid4()}/batches").status_code,
            client.get(f"{API}/products/{uuid.uuid4()}/barcode-profile").status_code,
        ]

    assert statuses == [503, 503, 503, 503]
