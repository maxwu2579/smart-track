"""Exception text must not leak into responses or logs in any environment (P1-02)."""

import json
import logging
import traceback
from collections.abc import Callable

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient

from tests.conftest import (
    SECRET_IN_BODY,
    SECRET_IN_CAUSE,
    SECRET_IN_EXCEPTION,
    SECRET_IN_HEADER,
)

ALL_SECRETS = (SECRET_IN_EXCEPTION, SECRET_IN_CAUSE, SECRET_IN_BODY, SECRET_IN_HEADER)
PRODUCTION = {"environment": "production", "installation_id": "synthetic-install-01"}
ENVIRONMENTS = [{"environment": "development"}, {"environment": "test"}, PRODUCTION]


def _provoke_errors(app: FastAPI) -> list[str]:
    """Triggers every synthetic failure and returns the response bodies."""
    headers = {"Authorization": f"Bearer {SECRET_IN_HEADER}"}
    with TestClient(app) as client:
        responses = [
            client.get("/api/v1/_test/boom", headers=headers),
            client.post(
                "/api/v1/_test/boom-with-body",
                headers=headers,
                json={"username": "synthetic-user", "password": SECRET_IN_BODY},
            ),
            # Rejected by validation: the body never reaches the endpoint.
            client.post(
                "/api/v1/_test/boom-with-body", headers=headers, json={"password": SECRET_IN_BODY}
            ),
            client.get(f"/api/v1/_test/items/{SECRET_IN_BODY}?token={SECRET_IN_HEADER}"),
        ]
    assert [r.status_code for r in responses] == [500, 500, 422, 422]
    return [r.text for r in responses]


def _error_records(stderr: str) -> list[dict[str, object]]:
    records = [json.loads(line) for line in stderr.splitlines() if line]
    return [r for r in records if r["level"] == "ERROR"]


@pytest.mark.parametrize("settings", ENVIRONMENTS, ids=lambda s: s["environment"])
def test_secrets_never_reach_responses_or_logs(
    capsys: pytest.CaptureFixture[str],
    make_app: Callable[..., FastAPI],
    settings: dict[str, str],
) -> None:
    bodies = _provoke_errors(make_app(**settings))

    captured = capsys.readouterr()
    for secret in ALL_SECRETS:
        assert all(secret not in body for body in bodies)
        assert secret not in captured.err
        assert secret not in captured.out
    assert "Traceback" not in captured.err + captured.out + "".join(bodies)


@pytest.mark.parametrize("settings", ENVIRONMENTS, ids=lambda s: s["environment"])
def test_every_stderr_line_is_structured_json(
    capsys: pytest.CaptureFixture[str],
    make_app: Callable[..., FastAPI],
    settings: dict[str, str],
) -> None:
    _provoke_errors(make_app(**settings))

    # A raw traceback printed past the formatter would not parse as JSON.
    for line in capsys.readouterr().err.splitlines():
        assert isinstance(json.loads(line), dict)


@pytest.mark.parametrize("environment", ["development", "test"])
def test_non_production_error_log_is_still_diagnosable(
    capsys: pytest.CaptureFixture[str], make_app: Callable[..., FastAPI], environment: str
) -> None:
    with TestClient(make_app(environment=environment)) as client:
        response = client.get("/api/v1/_test/boom")

    error = _error_records(capsys.readouterr().err)[0]
    assert error["error_code"] == "internal_error"
    assert error["correlation_id"] == response.headers["X-Correlation-ID"]
    assert error["exception_type"] == "RuntimeError"
    assert error["caused_by"] == ["ValueError"]
    # Where it was raised, without what it said.
    assert any("conftest.py" in frame and " in boom" in frame for frame in error["stack"])


def test_production_error_log_has_no_stack(
    capsys: pytest.CaptureFixture[str], make_app: Callable[..., FastAPI]
) -> None:
    with TestClient(make_app(**PRODUCTION)) as client:
        response = client.get("/api/v1/_test/boom")

    error = _error_records(capsys.readouterr().err)[0]
    assert "stack" not in error
    assert error["exception_type"] == "RuntimeError"
    assert error["error_code"] == "internal_error"
    assert error["correlation_id"] == response.headers["X-Correlation-ID"]


def test_traceback_preformatted_into_a_message_is_removed(
    capsys: pytest.CaptureFixture[str], app: FastAPI
) -> None:
    # The web server logs a failed startup hook this way: as text, not as exc_info.
    try:
        raise RuntimeError(f"startup failed, password={SECRET_IN_EXCEPTION}")
    except RuntimeError:
        logging.getLogger("synthetic.server").error(traceback.format_exc())
        logging.getLogger("synthetic.server").error("Startup failed.\n%s", traceback.format_exc())

    err = capsys.readouterr().err
    assert SECRET_IN_EXCEPTION not in err
    assert "Traceback" not in err
    messages = [r["message"] for r in _error_records(err)]
    assert messages[0].startswith("[traceback removed")
    assert messages[1].startswith("Startup failed.")


def test_exceptions_logged_by_other_components_are_also_sanitised(
    capsys: pytest.CaptureFixture[str], app: FastAPI
) -> None:
    # Third-party loggers (uvicorn, future libraries) share the same formatter.
    try:
        raise ConnectionError(f"could not connect: password={SECRET_IN_EXCEPTION}")
    except ConnectionError:
        logging.getLogger("synthetic.third_party").exception("Connection failed")

    err = capsys.readouterr().err
    assert SECRET_IN_EXCEPTION not in err
    assert _error_records(err)[0]["exception_type"] == "ConnectionError"
