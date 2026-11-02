"""Batch endpoints and use cases, checked without PostgreSQL.

Request validation, route availability and what is deliberately absent. Storage,
relationships and concurrency against a real server are in
test_batches_integration.py. Loopback-only access to these routes is covered,
with every other unauthenticated route, in test_loopback_only.py.
"""

import uuid
from collections.abc import Callable, Iterator

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient

from app.application import batches as use_cases
from app.domain.product_configuration import CODE_MAX_LENGTH, InvalidConfigurationValueError
from app.infrastructure.database import Database, DatabaseCommitOutcomeUnknownError
from tests.conftest import loopback_client
from tests.database_support import DB_PASSWORD, unreachable_database_url

SYNTHETIC_INPUT = "SYNTHETIC_REJECTED_INPUT_6b1d"
AN_ID = "00000000-0000-4000-8000-000000000001"
OTHER_ID = "00000000-0000-4000-8000-000000000002"
BATCHES = f"/api/v1/factories/{AN_ID}/batches"


@pytest.fixture
def api(make_app: Callable[..., FastAPI]) -> Iterator[TestClient]:
    # A database is configured but nothing listens there. Requests rejected by
    # validation never reach it; the others answer 503.
    with loopback_client(make_app(database_url=unreachable_database_url())) as client:
        yield client


# --- use cases validate before touching the database -----------------------


def test_invalid_batch_code_is_rejected_before_any_connection() -> None:
    database = Database(unreachable_database_url())
    try:
        for code in ("", "  ", " B1", "B1 ", "B\n1", "x" * (CODE_MAX_LENGTH + 1), None, 12):
            # The value error, not DatabaseUnavailableError: nothing was opened.
            with pytest.raises(InvalidConfigurationValueError) as excinfo:
                use_cases.create_batch(
                    database,
                    factory_id=uuid.uuid4(),
                    code=code,  # type: ignore[arg-type]
                )
            assert excinfo.value.field == "code"
        assert database.engine.pool.checkedout() == 0
    finally:
        database.dispose()


# --- HTTP: request validation ----------------------------------------------


@pytest.mark.parametrize(
    "body",
    [
        {},
        {"code": ""},
        {"code": "   "},
        {"code": " B1"},
        {"code": "B1 "},
        {"code": 12},
        {"code": None},
        {"code": "x" * (CODE_MAX_LENGTH + 1)},
        # Nothing but the code can be supplied: no status, no Product, no profile.
        {"code": "B1", "status": "open"},
        {"code": "B1", "product_id": OTHER_ID},
        {"code": "B1", "profile_version_id": OTHER_ID},
        {"code": "B1", "id": OTHER_ID},
    ],
)
def test_invalid_batch_is_rejected(api: TestClient, body: dict[str, object]) -> None:
    response = api.post(BATCHES, json=body)

    assert response.status_code == 422
    assert response.json()["error_code"] == "validation_error"


def test_validation_error_does_not_echo_the_rejected_value(api: TestClient) -> None:
    for body in ({"code": f" {SYNTHETIC_INPUT}"}, {"code": "B1", SYNTHETIC_INPUT: SYNTHETIC_INPUT}):
        response = api.post(BATCHES, json=body)

        assert response.status_code == 422
        assert SYNTHETIC_INPUT not in response.json()["message"]
        assert all(SYNTHETIC_INPUT not in d["message"] for d in response.json()["details"])


def test_identifiers_in_the_path_must_be_uuids(api: TestClient) -> None:
    for method, path in (
        ("get", "/api/v1/factories/not-a-uuid/batches"),
        ("post", "/api/v1/factories/not-a-uuid/batches"),
        ("get", "/api/v1/batches/not-a-uuid"),
        ("get", "/api/v1/batches/not-a-uuid/products"),
        ("put", f"/api/v1/batches/not-a-uuid/products/{AN_ID}"),
        ("put", f"/api/v1/batches/{AN_ID}/products/not-a-uuid"),
        ("get", "/api/v1/products/not-a-uuid/batches"),
    ):
        kwargs = {"json": {"code": "B1"}} if method == "post" else {}
        assert getattr(api, method)(path, **kwargs).status_code == 422


def test_there_is_no_update_close_removal_or_delete(api: TestClient) -> None:
    # Lifecycle and the rules for changing associations are not decided (P-12).
    for method, path in (
        ("put", f"/api/v1/batches/{AN_ID}"),
        ("patch", f"/api/v1/batches/{AN_ID}"),
        ("delete", f"/api/v1/batches/{AN_ID}"),
        ("delete", f"/api/v1/batches/{AN_ID}/products/{OTHER_ID}"),
        ("patch", f"/api/v1/batches/{AN_ID}/products/{OTHER_ID}"),
        ("post", f"/api/v1/batches/{AN_ID}/products"),
        ("delete", BATCHES),
    ):
        assert getattr(api, method)(path).status_code == 405
    for path in (
        f"/api/v1/batches/{AN_ID}/close",
        f"/api/v1/batches/{AN_ID}/reopen",
        f"/api/v1/batches/{AN_ID}/open",
        f"/api/v1/factories/{AN_ID}/batches/current",
        f"/api/v1/factories/{AN_ID}/batches/active",
    ):
        assert api.post(path).status_code in (404, 405)


# --- HTTP: database not usable ---------------------------------------------


def test_unreachable_database_is_503_without_details(api: TestClient) -> None:
    for response in (
        api.get(BATCHES),
        api.post(BATCHES, json={"code": "B1"}),
        api.get(f"/api/v1/batches/{AN_ID}"),
        api.put(f"/api/v1/batches/{AN_ID}/products/{OTHER_ID}"),
        api.get(f"/api/v1/batches/{AN_ID}/products"),
        api.get(f"/api/v1/products/{AN_ID}/batches"),
    ):
        assert response.status_code == 503
        assert response.json()["message"] == "The database is not available."
        for forbidden in (DB_PASSWORD, "synthetic_user", "127.0.0.1"):
            assert forbidden not in response.text


def test_database_not_configured_is_503(app: FastAPI) -> None:
    with loopback_client(app) as client:
        response = client.get(BATCHES)

    assert response.status_code == 503
    assert response.json()["error_code"] == "service_unavailable"


@pytest.mark.parametrize(
    ("use_case", "method", "path", "body"),
    [
        ("create_batch", "post", BATCHES, {"code": "B1"}),
        ("add_product_to_batch", "put", f"/api/v1/batches/{AN_ID}/products/{OTHER_ID}", None),
    ],
)
def test_unknown_commit_outcome_is_not_reported_as_a_failure_to_save(
    api: TestClient,
    monkeypatch: pytest.MonkeyPatch,
    use_case: str,
    method: str,
    path: str,
    body: dict[str, object] | None,
) -> None:
    def unknown(*args: object, **kwargs: object) -> None:
        raise DatabaseCommitOutcomeUnknownError()

    monkeypatch.setattr(use_cases, use_case, unknown)

    response = getattr(api, method)(path, **({"json": body} if body else {}))

    assert response.status_code == 500
    assert response.json()["error_code"] == "commit_outcome_unknown"
    assert "Check the current data before retrying" in response.json()["message"]


# --- HTTP: not offered in production ---------------------------------------


def test_batch_endpoints_require_a_station_credential_in_production(make_app: Callable[..., FastAPI]) -> None:
    app = make_app(
        environment="production",
        installation_id="synthetic-installation",
        database_url=unreachable_database_url(),
    )

    # A local connection without a station credential (revision 0009): refused before
    # anything is read.
    with loopback_client(app) as client:
        responses = [
            client.get(BATCHES),
            client.post(BATCHES, json={"code": "B1"}),
            client.get(f"/api/v1/batches/{AN_ID}"),
            client.put(f"/api/v1/batches/{AN_ID}/products/{OTHER_ID}"),
            client.get(f"/api/v1/batches/{AN_ID}/products"),
            client.get(f"/api/v1/products/{AN_ID}/batches"),
        ]
        health = client.get("/api/v1/health")

    assert [response.status_code for response in responses] == [401] * len(responses)
    assert health.status_code == 200
