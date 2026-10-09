from fastapi.testclient import TestClient

from app import __version__


def test_health_returns_ok(client: TestClient) -> None:
    response = client.get("/api/v1/health")

    assert response.status_code == 200
    assert response.json() == {
        "status": "ok",
        "service": "smart-track-backend",
        "version": __version__,
    }


def test_health_exposes_no_configuration(client: TestClient) -> None:
    body = client.get("/api/v1/health").text.lower()

    for forbidden in ("environment", "database", "host", "port", "installation", "password"):
        assert forbidden not in body


def test_health_is_only_served_under_the_version_prefix(client: TestClient) -> None:
    assert client.get("/health").status_code == 404
