import json
import uuid

import pytest
from fastapi.testclient import TestClient

HEADER = "X-Correlation-ID"


def test_supplied_correlation_id_is_echoed(client: TestClient) -> None:
    response = client.get("/api/v1/health", headers={HEADER: "synthetic-id-123"})

    assert response.headers[HEADER] == "synthetic-id-123"


def test_correlation_id_is_generated_when_missing(client: TestClient) -> None:
    first = client.get("/api/v1/health").headers[HEADER]
    second = client.get("/api/v1/health").headers[HEADER]

    assert uuid.UUID(first) and uuid.UUID(second)
    assert first != second


@pytest.mark.parametrize("unsafe", ["has space", "x" * 65, "semi;colon", "quote\"d"])
def test_unsafe_correlation_id_is_replaced(client: TestClient, unsafe: str) -> None:
    response = client.get("/api/v1/health", headers={HEADER: unsafe})

    assert response.headers[HEADER] != unsafe
    assert uuid.UUID(response.headers[HEADER])


def test_request_log_carries_correlation_id_and_route_template_only(
    capsys: pytest.CaptureFixture[str], client: TestClient
) -> None:
    client.get(
        "/api/v1/_test/items/42?barcode=SYNTHETIC-0001", headers={HEADER: "synthetic-req-log"}
    )

    err = capsys.readouterr().err
    records = [json.loads(line) for line in err.splitlines() if line]
    request_log = next(r for r in records if r["message"] == "Request completed")
    assert request_log["correlation_id"] == "synthetic-req-log"
    assert request_log["route"] == "/api/v1/_test/items/{item_id}"
    assert request_log["status_code"] == 200
    assert "SYNTHETIC-0001" not in err


def test_request_log_uses_full_versioned_route(
    capsys: pytest.CaptureFixture[str], client: TestClient
) -> None:
    client.get("/api/v1/health")
    client.get("/api/v1/synthetic-unknown-path")

    records = [json.loads(line) for line in capsys.readouterr().err.splitlines() if line]
    routes = [r["route"] for r in records if r["message"] == "Request completed"]
    assert routes == ["/api/v1/health", "unmatched"]
