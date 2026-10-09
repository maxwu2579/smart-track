import json

import pytest
from fastapi.testclient import TestClient


def test_unknown_route_uses_standard_error_body(client: TestClient) -> None:
    response = client.get("/api/v1/does-not-exist")

    assert response.status_code == 404
    body = response.json()
    assert set(body) == {"error_code", "message", "correlation_id"}
    assert body["error_code"] == "not_found"
    assert body["correlation_id"] == response.headers["X-Correlation-ID"]


def test_wrong_method_uses_standard_error_body(client: TestClient) -> None:
    response = client.post("/api/v1/health")

    assert response.status_code == 405
    assert response.json()["error_code"] == "method_not_allowed"


def test_validation_error_lists_fields_without_echoing_input(client: TestClient) -> None:
    response = client.get("/api/v1/_test/items/synthetic-not-a-number")

    assert response.status_code == 422
    body = response.json()
    assert body["error_code"] == "validation_error"
    assert body["details"][0]["field"] == "path.item_id"
    assert "synthetic-not-a-number" not in response.text


def test_unhandled_error_is_safe_for_users(client: TestClient) -> None:
    response = client.get("/api/v1/_test/boom")

    assert response.status_code == 500
    body = response.json()
    assert body == {
        "error_code": "internal_error",
        "message": "An unexpected error occurred.",
        "correlation_id": response.headers["X-Correlation-ID"],
    }
    assert "SYNTHETIC" not in response.text
    assert "Traceback" not in response.text


def test_unhandled_error_is_logged_with_correlation_id(
    capsys: pytest.CaptureFixture[str], client: TestClient
) -> None:
    client.get("/api/v1/_test/boom", headers={"X-Correlation-ID": "synthetic-log-check"})

    records = [json.loads(line) for line in capsys.readouterr().err.splitlines() if line]
    error = next(r for r in records if r["level"] == "ERROR")
    assert error["correlation_id"] == "synthetic-log-check"
    assert error["exception_type"] == "RuntimeError"
    assert {"timestamp", "level", "component", "message"} <= set(error)
