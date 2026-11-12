"""The internal Fake-only scan slice endpoints, checked without PostgreSQL.

Where they are offered and to whom, request validation, and the HTTP form of each
outcome. Evaluation against stored profiles, persistence, History and dispatch
state against a real server are in test_scan_events_integration.py.
"""

import uuid
from collections.abc import Callable, Iterator
from contextlib import contextmanager
from datetime import UTC, datetime
from decimal import Decimal
from types import SimpleNamespace

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient
from uvicorn.middleware.proxy_headers import ProxyHeadersMiddleware

from app.application import history_setting, reject_dispatch, scan_events
from app.application.scan_observations import (
    IdempotencyConflictError,
    ProductContextNotUsableError,
)
from app.config import ConfigurationError, Settings, load_settings
from app.domain.scan_event import (
    SCAN_EVENT_FINGERPRINT_VERSION,
    RedReason,
    RejectState,
    ScanEvent,
    ScanResult,
)
from app.domain.scan_observation import BarcodeClaim
from app.infrastructure.database import (
    DatabaseCommitOutcomeUnknownError,
    DatabaseTransactionError,
    DatabaseUnavailableError,
)
from app.main import create_app
from tests.conftest import loopback_client
from tests.database_support import DB_PASSWORD, unreachable_database_url

SYNTHETIC_BARCODE = "SYNTHETIC_BARCODE_VALUE_5d7c"
EVENT_ID = "00000000-0000-4000-8000-0000000000e1"
PRODUCT_ID = "00000000-0000-4000-8000-0000000000a1"
BATCH_ID = "00000000-0000-4000-8000-0000000000b1"
PROFILE_ID = "00000000-0000-4000-8000-0000000000c1"
ATTEMPT_ID = "00000000-0000-4000-8000-0000000000d1"
FAKE = "/api/v1/internal/fake"
EVENTS = f"{FAKE}/scan-events"
EVENT = f"{EVENTS}/{EVENT_ID}"
HISTORY = f"{FAKE}/history-setting"
REJECT = f"{FAKE}/reject-requests/{EVENT_ID}"
WARNINGS = f"{FAKE}/reject-requests/warnings"
NOW = datetime(2026, 1, 2, 3, 4, 5, tzinfo=UTC)

BODY: dict[str, object] = {
    "source_event_id": EVENT_ID,
    "product_id": PRODUCT_ID,
    "batch_id": BATCH_ID,
    "barcode": SYNTHETIC_BARCODE,
    "camera_score": 90,
    "camera_count": 12,
    "captured_at": "2026-01-02T03:04:05.123456Z",
}
START = {"attempt_id": ATTEMPT_ID}
RESULT = {"attempt_id": ATTEMPT_ID, "outcome": "DISPATCHED"}

# (method, path, JSON body) for every route of the scan slice.
ROUTES: list[tuple[str, str, dict[str, object] | None]] = [
    ("POST", EVENTS, BODY),
    ("GET", EVENT, None),
    ("GET", HISTORY, None),
    ("PUT", HISTORY, {"enabled": False}),
    ("GET", WARNINGS, None),
    ("GET", REJECT, None),
    ("POST", f"{REJECT}/dispatch-start", START),
    ("POST", f"{REJECT}/dispatch-result", RESULT),
]

SPOOFED_HEADERS = {
    "Host": "127.0.0.1:8000",
    "X-Forwarded-For": "127.0.0.1",
    "X-Forwarded-Host": "127.0.0.1",
    "X-Real-IP": "127.0.0.1",
    "Forwarded": "for=127.0.0.1;host=127.0.0.1",
}


def _body(**changes: object) -> dict[str, object]:
    return {**BODY, **changes}


def _without(field: str) -> dict[str, object]:
    return {name: value for name, value in BODY.items() if name != field}


def _statuses(client: TestClient) -> list[int]:
    return [client.request(method, path, json=body).status_code for method, path, body in ROUTES]


@pytest.fixture
def fake_app(make_app: Callable[..., FastAPI]) -> FastAPI:
    # The mode is switched on; a database is configured but nothing listens
    # there. Requests rejected by validation never reach it; others answer 503.
    return make_app(internal_fake_scan_enabled=True, database_url=unreachable_database_url())


@pytest.fixture
def api(fake_app: FastAPI) -> Iterator[TestClient]:
    with loopback_client(fake_app) as client:
        yield client


def _remote(app: object, headers: dict[str, str] | None = None) -> TestClient:
    """A connection from another machine to a server bound to a LAN address."""
    return TestClient(
        app,  # type: ignore[arg-type]
        base_url="http://192.168.1.20:8000",
        client=("192.168.1.50", 40000),
        headers=headers,
    )


# --- opt-in, never in production, loopback only ------------------------------


def test_routes_do_not_exist_unless_the_mode_is_enabled(app: FastAPI) -> None:
    with loopback_client(app) as client:
        assert _statuses(client) == [404] * len(ROUTES)
        assert "/internal/fake" not in client.get("/openapi.json").text


@pytest.mark.parametrize("environment", ["development", "test"])
def test_enabled_mode_reaches_every_route(
    make_app: Callable[..., FastAPI], environment: str
) -> None:
    app = make_app(environment=environment, internal_fake_scan_enabled=True)

    with loopback_client(app) as client:
        # Past routing, the loopback check and validation: only the database is missing.
        assert _statuses(client) == [503] * len(ROUTES)


def test_production_configuration_rejects_the_mode() -> None:
    with pytest.raises(ConfigurationError, match="internal_fake_scan_enabled cannot be true"):
        load_settings(
            _env_file=None,
            environment="production",
            installation_id="synthetic-installation",
            internal_fake_scan_enabled=True,
        )


def test_production_application_never_mounts_the_routes() -> None:
    settings = Settings(
        _env_file=None,
        environment="production",
        installation_id="synthetic-installation",
        database_url=unreachable_database_url(),
    )
    # Even with settings that got past validation some other way.
    for candidate in (settings, settings.model_copy(update={"internal_fake_scan_enabled": True})):
        app = create_app(candidate)
        for client in (loopback_client(app), _remote(app, SPOOFED_HEADERS)):
            with client:
                assert _statuses(client) == [404] * len(ROUTES)
                assert client.get("/api/v1/health").status_code == 200


@pytest.mark.parametrize(
    ("peer", "local"),
    [
        (("192.168.1.50", 40000), "192.168.1.20"),
        (("192.168.1.20", 40000), "192.168.1.20"),
        (("127.0.0.1", 40000), "192.168.1.20"),
        (("192.168.1.50", 40000), "127.0.0.1"),
        (("127.0.0.1", 40000), "0.0.0.0"),
        (None, "127.0.0.1"),
        (("testclient", 50000), "127.0.0.1"),
        (("localhost", 40000), "localhost"),
    ],
)
def test_non_loopback_connection_is_refused_on_every_route(
    fake_app: FastAPI, peer: tuple[str, int] | None, local: str
) -> None:
    with TestClient(fake_app, base_url=f"http://{local}:8000", client=peer) as client:  # type: ignore[arg-type]
        assert _statuses(client) == [403] * len(ROUTES)


def test_headers_cannot_make_a_remote_request_look_local(fake_app: FastAPI) -> None:
    with _remote(fake_app, SPOOFED_HEADERS) as client:
        assert _statuses(client) == [403] * len(ROUTES)
    # Not even through a server that trusts forwarding headers from anyone.
    with _remote(ProxyHeadersMiddleware(fake_app, trusted_hosts="*"), SPOOFED_HEADERS) as client:
        assert _statuses(client) == [403] * len(ROUTES)


def test_refusal_comes_before_validation_and_before_the_database(
    fake_app: FastAPI, monkeypatch: pytest.MonkeyPatch
) -> None:
    def must_not_run(*args: object, **kwargs: object) -> None:
        raise AssertionError("a use case ran for a refused request")

    monkeypatch.setattr(scan_events, "process_scan_event", must_not_run)
    monkeypatch.setattr(history_setting, "set_history_setting", must_not_run)
    monkeypatch.setattr(reject_dispatch, "start_dispatch", must_not_run)
    monkeypatch.setattr(reject_dispatch, "record_dispatch_result", must_not_run)

    with _remote(fake_app) as client:
        responses = [
            client.post(EVENTS, json=BODY),
            client.post(EVENTS, json={}),
            client.put(HISTORY, json={"enabled": False}),
            client.put(HISTORY, json={}),
            client.post(f"{REJECT}/dispatch-start", json=START),
            client.post(f"{REJECT}/dispatch-result", json=RESULT),
            client.get(f"{EVENTS}/not-a-uuid"),
        ]

    assert [response.status_code for response in responses] == [403] * len(responses)
    assert fake_app.state.database.engine.pool.checkedout() == 0


# --- request validation ------------------------------------------------------


@pytest.mark.parametrize(
    "body",
    [
        {},
        _without("source_event_id"),
        _without("product_id"),
        _without("barcode"),
        _without("camera_score"),
        _without("camera_count"),
        _without("captured_at"),
        _body(source_event_id="not-a-uuid"),
        _body(product_id=None),
        _body(batch_id="not-a-uuid"),
        _body(barcode=None),
        _body(barcode="x" * 257),
        _body(barcode="   "),
        _body(barcode="A\x00B"),
        _body(camera_score=None),
        _body(camera_score=True),
        _body(camera_score="high"),
        _body(camera_score=1e20),
        _body(camera_count=None),
        _body(camera_count="12"),
        _body(camera_count=-1),
        _body(camera_count=1.5),
        _body(captured_at=None),
        _body(captured_at="yesterday"),
        # No offset: which instant it is cannot be known.
        _body(captured_at="2026-01-02T03:04:05"),
        # Nothing but the observation can be supplied. In particular no result,
        # no reason, no limit, no profile and no History choice.
        _body(result="PASS"),
        _body(reasons=[]),
        _body(min_camera_score=0),
        _body(expected_camera_count=0),
        _body(profile_version_id=PROFILE_ID),
        _body(history_recorded=False),
        _body(reject_request=None),
        _body(skip_reject=True),
    ],
)
def test_invalid_scan_event_is_rejected_before_the_database(
    api: TestClient, fake_app: FastAPI, body: dict[str, object]
) -> None:
    response = api.post(EVENTS, json=body)

    # 422, not the 503 a request reaching the unreachable database would get.
    assert response.status_code == 422
    assert response.json()["error_code"] == "validation_error"
    assert fake_app.state.database.engine.pool.checkedout() == 0


@pytest.mark.parametrize(
    "body",
    [
        BODY,
        _without("batch_id"),
        _body(barcode=""),
        _body(barcode="😀" * 256),
        _body(barcode=" A1 "),
        _body(camera_score=0, camera_count=0),
        _body(camera_score=-5.25),
        _body(captured_at="2026-01-02T11:04:05+08:00"),
    ],
)
def test_valid_scan_event_gets_past_validation(api: TestClient, body: dict[str, object]) -> None:
    # 503 is the unreachable database: the request was accepted as a scan event.
    assert api.post(EVENTS, json=body).status_code == 503


def test_validation_error_does_not_echo_the_barcode(api: TestClient) -> None:
    for body in (_body(barcode=SYNTHETIC_BARCODE * 20), _body(**{SYNTHETIC_BARCODE: 1})):
        response = api.post(EVENTS, json=body)

        assert response.status_code == 422
        # Field names are reported; no rejected value ever is.
        assert SYNTHETIC_BARCODE not in response.json()["message"]
        assert all(SYNTHETIC_BARCODE not in d["message"] for d in response.json()["details"])


@pytest.mark.parametrize(
    ("method", "path", "body"),
    [
        ("put", HISTORY, {}),
        ("put", HISTORY, {"enabled": None}),
        ("put", HISTORY, {"enabled": "false"}),
        ("put", HISTORY, {"enabled": 0}),
        ("put", HISTORY, {"enabled": False, "delete_existing": True}),
        ("post", f"{REJECT}/dispatch-start", {}),
        ("post", f"{REJECT}/dispatch-start", {"attempt_id": "not-a-uuid"}),
        ("post", f"{REJECT}/dispatch-start", {**START, "force": True}),
        ("post", f"{REJECT}/dispatch-result", {"attempt_id": ATTEMPT_ID}),
        ("post", f"{REJECT}/dispatch-result", {"outcome": "DISPATCHED"}),
        ("post", f"{REJECT}/dispatch-result", {**RESULT, "outcome": "PENDING"}),
        ("post", f"{REJECT}/dispatch-result", {**RESULT, "outcome": "DISPATCHING"}),
        ("post", f"{REJECT}/dispatch-result", {**RESULT, "outcome": "EXPIRED"}),
        ("post", f"{REJECT}/dispatch-result", {**RESULT, "outcome": "REJECTED"}),
        ("post", f"{REJECT}/dispatch-result", {**RESULT, "outcome": "dispatched"}),
        ("get", f"{FAKE}/reject-requests/not-a-uuid", None),
        ("post", f"{FAKE}/reject-requests/not-a-uuid/dispatch-start", START),
    ],
)
def test_invalid_setting_and_dispatch_requests_are_rejected(
    api: TestClient, method: str, path: str, body: dict[str, object] | None
) -> None:
    kwargs = {} if body is None else {"json": body}
    assert getattr(api, method)(path, **kwargs).status_code == 422


@pytest.mark.parametrize(
    "query",
    [
        "limit=0",
        "limit=-1",
        "limit=201",
        "limit=100000",
        "limit=abc",
        "limit=1.5",
        "limit=",
        "cursor=",
        "cursor=not-a-cursor",
        "cursor=" + "A" * 201,
        # Well-formed base64 that does not name a position.
        "cursor=bm9uc2Vuc2U=",
        "cursor=MjAyNi0wMS0wMlQwMzowNDowNXxub3QtYS11dWlk",
    ],
)
def test_invalid_warning_page_parameters_are_rejected_before_the_database(
    api: TestClient, fake_app: FastAPI, query: str
) -> None:
    response = api.get(f"{WARNINGS}?{query}")

    assert response.status_code == 422
    assert response.json()["error_code"] == "validation_error"
    assert fake_app.state.database.engine.pool.checkedout() == 0


@pytest.mark.parametrize("query", ["", "limit=1", "limit=50", "limit=200"])
def test_valid_warning_page_parameters_get_past_validation(api: TestClient, query: str) -> None:
    assert api.get(f"{WARNINGS}?{query}").status_code == 503


def test_warning_page_size_is_bounded() -> None:
    assert reject_dispatch.WARNINGS_PAGE_SIZE_DEFAULT == 50
    assert reject_dispatch.WARNINGS_PAGE_SIZE_MAX == 200


def test_warnings_response_always_says_how_many_exist_and_whether_more_remain(
    api: TestClient, monkeypatch: pytest.MonkeyPatch
) -> None:
    seen: list[dict[str, object]] = []

    def page(database: object, **kwargs: object) -> reject_dispatch.WarningsPage:
        seen.append(kwargs)
        return reject_dispatch.WarningsPage(
            items=(_reject_view(RejectState.UNCERTAIN),),
            total_count=731,
            has_more=True,
            next_cursor="synthetic-cursor",
        )

    monkeypatch.setattr(reject_dispatch, "list_warnings", page)

    body = api.get(f"{WARNINGS}?limit=1").json()

    assert set(body) == {"items", "total_count", "has_more", "next_cursor"}
    assert (body["total_count"], body["has_more"], body["next_cursor"]) == (
        731,
        True,
        "synthetic-cursor",
    )
    assert [item["warning"] for item in body["items"]] == ["OUTCOME_UNCERTAIN"]
    assert seen == [{"limit": 1, "cursor": None}]


def test_there_is_no_way_to_change_delete_resend_or_search(api: TestClient) -> None:
    for method, path in (
        ("put", EVENT),
        ("patch", EVENT),
        ("delete", EVENT),
        ("get", EVENTS),
        ("delete", HISTORY),
        ("post", HISTORY),
        ("put", REJECT),
        ("patch", REJECT),
        ("delete", REJECT),
        ("get", f"{REJECT}/dispatch-start"),
    ):
        assert getattr(api, method)(path).status_code == 405
    # No resend, reset, expiry or cancel; no listing of all requests or of
    # decisions; no History query in this increment; nothing searches by Barcode.
    for path in (
        f"{REJECT}/resend",
        f"{REJECT}/retry",
        f"{REJECT}/reset",
        f"{REJECT}/expire",
        f"{REJECT}/cancel",
        f"{REJECT}/dispatch",
    ):
        assert api.post(path).status_code == 404
    for path in (
        f"{FAKE}/reject-requests",
        f"{FAKE}/scan-decisions",
        f"{FAKE}/scan-history",
        f"{FAKE}/history",
        f"{FAKE}/history-setting/changes",
    ):
        assert api.get(path).status_code == 404
    # The station API (revision 0009) submits scan events; it has no listing either.
    assert api.get("/api/v1/scan-events").status_code == 405


def test_unreachable_database_is_503_without_details(api: TestClient) -> None:
    for method, path, body in ROUTES:
        response = api.request(method, path, json=body)

        assert response.status_code == 503
        assert response.json()["message"] == "The database is not available."
        for forbidden in (DB_PASSWORD, "synthetic_user", SYNTHETIC_BARCODE):
            assert forbidden not in response.text


# --- outcomes of the use cases, as HTTP --------------------------------------


def _reject_view(state: RejectState = RejectState.PENDING) -> reject_dispatch.RejectRequestView:
    started = state is not RejectState.PENDING
    finished = state not in (RejectState.PENDING, RejectState.DISPATCHING)
    return reject_dispatch.RejectRequestView(
        source_event_id=uuid.UUID(EVENT_ID),
        barcode=SYNTHETIC_BARCODE,
        reasons=(RedReason.DUPLICATE, RedReason.LOW_SCORE),
        state=state,
        warning=reject_dispatch._WARNINGS[state],
        dispatch_attempt_id=uuid.UUID(ATTEMPT_ID) if started else None,
        dispatch_started_at=NOW if started else None,
        dispatch_result_at=NOW if finished else None,
        created_at=NOW,
    )


def _processed(
    result: ScanResult = ScanResult.RED, *, replayed: bool = False
) -> scan_events.ProcessedScan:
    red = result is ScanResult.RED
    return scan_events.ProcessedScan(
        source_event_id=uuid.UUID(EVENT_ID),
        result=result,
        reasons=(RedReason.DUPLICATE, RedReason.LOW_SCORE) if red else (),
        barcode_claim=BarcodeClaim.DUPLICATE if red else BarcodeClaim.FIRST_OCCURRENCE,
        product_id=uuid.UUID(PRODUCT_ID),
        batch_id=uuid.UUID(BATCH_ID),
        profile_version_id=uuid.UUID(PROFILE_ID),
        min_camera_score=Decimal("95.5"),
        expected_camera_count=12,
        history_recorded=True,
        reject_request=_reject_view() if red else None,
        recorded_at=NOW,
        replayed=replayed,
    )


def test_new_event_is_201_and_a_replay_is_200(
    api: TestClient, monkeypatch: pytest.MonkeyPatch
) -> None:
    seen: list[ScanEvent] = []
    answers = [_processed(), _processed(replayed=True)]

    def process(database: object, event: ScanEvent, operator: object = None, carton_extra: object = None) -> scan_events.ProcessedScan:
        seen.append(event)
        return answers[len(seen) - 1]

    monkeypatch.setattr(scan_events, "process_scan_event", process)

    first = api.post(EVENTS, json=BODY)
    again = api.post(EVENTS, json=BODY)

    assert (first.status_code, again.status_code) == (201, 200)
    assert first.json() == {
        "source_event_id": EVENT_ID,
        "result": "RED",
        "reasons": ["DUPLICATE", "LOW_SCORE"],
        "barcode_claim": "DUPLICATE",
        "product_id": PRODUCT_ID,
        "batch_id": BATCH_ID,
        "profile_version_id": PROFILE_ID,
        "min_camera_score": "95.5",
        "expected_camera_count": 12,
        "history_recorded": True,
        "reject_request": {
            "source_event_id": EVENT_ID,
            "barcode": SYNTHETIC_BARCODE,
            "reasons": ["DUPLICATE", "LOW_SCORE"],
            "state": "PENDING",
            "warning": "NOT_DISPATCHED",
            "dispatch_attempt_id": None,
            "dispatch_started_at": None,
            "dispatch_result_at": None,
            "created_at": "2026-01-02T03:04:05Z",
        },
        "recorded_at": "2026-01-02T03:04:05Z",
        "replayed": False,
        # Phase 1.1G-M1 members: an event without extra Camera fields carries none.
        "traceability_recorded": True,
        "camera_fields": None,
        "camera_field_issues": None,
        "uncatalogued_field_names": [],
        # Phase 1.1G-M2 members: no fixed field applied.
        "fixed_fields": None,
        "uncatalogued_fixed_field_names": [],
    }
    assert again.json() == {**first.json(), "replayed": True}
    # The event reached the use case exactly as sent.
    assert seen[0].observation.barcode == SYNTHETIC_BARCODE
    assert seen[0].observation.camera_score == Decimal("90")
    assert seen[0].captured_at == datetime(2026, 1, 2, 3, 4, 5, 123456, tzinfo=UTC)


@pytest.mark.parametrize("result", [ScanResult.PASS, ScanResult.NO_READ])
def test_pass_and_no_read_carry_no_reject_request(
    api: TestClient, monkeypatch: pytest.MonkeyPatch, result: ScanResult
) -> None:
    monkeypatch.setattr(
        scan_events, "process_scan_event", lambda database, event, operator=None, carton_extra=None: _processed(result)
    )

    body = api.post(EVENTS, json=BODY).json()

    assert body["result"] == result.value
    assert body["reasons"] == []
    assert body["reject_request"] is None


def test_no_response_says_a_product_was_physically_rejected(
    api: TestClient, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setattr(
        reject_dispatch,
        "get_reject_request",
        lambda database, source_event_id: _reject_view(RejectState.DISPATCHED),
    )

    body = api.get(REJECT).json()

    assert body["state"] == "DISPATCHED"
    assert body["warning"] is None
    for word in ("rejected", "REJECTED", "physical", "M420", "confirmed"):
        assert word not in str(body)


@pytest.mark.parametrize(
    ("error", "status_code", "error_code"),
    [
        (IdempotencyConflictError, 409, "idempotency_conflict"),
        (ProductContextNotUsableError, 409, "product_context_not_usable"),
        (DatabaseTransactionError, 500, "internal_error"),
        (DatabaseUnavailableError, 503, "service_unavailable"),
        (RuntimeError, 500, "internal_error"),
    ],
)
def test_refusals_and_known_failures_carry_no_result(
    fake_app: FastAPI,
    monkeypatch: pytest.MonkeyPatch,
    error: type[Exception],
    status_code: int,
    error_code: str,
) -> None:
    def fail(*args: object, **kwargs: object) -> None:
        raise error()

    monkeypatch.setattr(scan_events, "process_scan_event", fail)

    with TestClient(
        fake_app,
        base_url="http://127.0.0.1:8000",
        client=("127.0.0.1", 50000),
        raise_server_exceptions=False,
    ) as client:
        response = client.post(EVENTS, json=BODY)

    assert response.status_code == status_code
    assert response.json()["error_code"] == error_code
    # An error is never a scan result: nothing to show as PASS, nothing to dispatch.
    assert "result" not in response.json()
    assert "reject_request" not in response.json()
    assert SYNTHETIC_BARCODE not in response.text


def test_unknown_commit_outcome_is_neither_a_failure_nor_a_result(
    api: TestClient, monkeypatch: pytest.MonkeyPatch
) -> None:
    def unknown(*args: object, **kwargs: object) -> None:
        raise DatabaseCommitOutcomeUnknownError()

    monkeypatch.setattr(scan_events, "process_scan_event", unknown)

    response = api.post(EVENTS, json=BODY)

    assert response.status_code == 500
    assert response.json()["error_code"] == "commit_outcome_unknown"
    message = response.json()["message"]
    assert "not known whether the scan event was recorded" in message
    assert "same source_event_id" in message
    assert "do not use a new ID" in message
    for wrong in ("not saved", "failed", "rolled back", "pass"):
        assert wrong not in message.lower()
    assert "result" not in response.json()
    assert "reject_request" not in response.json()


def test_missing_scan_event_and_reject_request_are_404(
    api: TestClient, monkeypatch: pytest.MonkeyPatch
) -> None:
    def no_event(*args: object, **kwargs: object) -> None:
        raise scan_events.ScanEventNotFoundError()

    def no_request(*args: object, **kwargs: object) -> None:
        raise reject_dispatch.RejectRequestNotFoundError()

    monkeypatch.setattr(scan_events, "get_scan_event", no_event)
    monkeypatch.setattr(reject_dispatch, "get_reject_request", no_request)
    monkeypatch.setattr(reject_dispatch, "start_dispatch", no_request)
    monkeypatch.setattr(reject_dispatch, "record_dispatch_result", no_request)

    assert api.get(EVENT).status_code == 404
    assert api.get(REJECT).status_code == 404
    assert api.post(f"{REJECT}/dispatch-start", json=START).status_code == 404
    assert api.post(f"{REJECT}/dispatch-result", json=RESULT).status_code == 404


def test_dispatch_start_reports_whether_the_attempt_is_authorised(
    api: TestClient, monkeypatch: pytest.MonkeyPatch
) -> None:
    answers = iter(
        [
            (_reject_view(RejectState.DISPATCHING), True),
            (_reject_view(RejectState.DISPATCHED), False),
        ]
    )
    seen: list[dict[str, object]] = []

    def start(database: object, **kwargs: object) -> object:
        seen.append(kwargs)
        return next(answers)

    monkeypatch.setattr(reject_dispatch, "start_dispatch", start)

    authorised = api.post(f"{REJECT}/dispatch-start", json=START)
    refused = api.post(f"{REJECT}/dispatch-start", json=START)

    # Both are 200: "not authorised" is an answer, not an error to retry around.
    assert (authorised.status_code, refused.status_code) == (200, 200)
    assert authorised.json()["authorised"] is True
    assert authorised.json()["reject_request"]["state"] == "DISPATCHING"
    assert authorised.json()["reject_request"]["warning"] == "OUTCOME_UNCERTAIN"
    assert refused.json()["authorised"] is False
    assert seen[0] == {
        "source_event_id": uuid.UUID(EVENT_ID),
        "attempt_id": uuid.UUID(ATTEMPT_ID),
    }


@pytest.mark.parametrize(
    ("error", "error_code"),
    [
        (reject_dispatch.DispatchNotStartedError, "dispatch_not_started"),
        (reject_dispatch.DispatchAttemptMismatchError, "dispatch_attempt_mismatch"),
        (reject_dispatch.DispatchResultConflictError, "dispatch_result_conflict"),
    ],
)
def test_dispatch_result_refusals_are_409(
    api: TestClient, monkeypatch: pytest.MonkeyPatch, error: type[Exception], error_code: str
) -> None:
    def fail(*args: object, **kwargs: object) -> None:
        raise error()

    monkeypatch.setattr(reject_dispatch, "record_dispatch_result", fail)

    response = api.post(f"{REJECT}/dispatch-result", json=RESULT)

    assert response.status_code == 409
    assert response.json()["error_code"] == error_code


@pytest.mark.parametrize("outcome", ["DISPATCHED", "DISPATCH_FAILED", "UNCERTAIN"])
def test_dispatch_result_passes_the_reported_outcome_on(
    api: TestClient, monkeypatch: pytest.MonkeyPatch, outcome: str
) -> None:
    seen: list[dict[str, object]] = []

    def record(database: object, **kwargs: object) -> object:
        seen.append(kwargs)
        return _reject_view(RejectState(outcome))

    monkeypatch.setattr(reject_dispatch, "record_dispatch_result", record)

    response = api.post(f"{REJECT}/dispatch-result", json={**RESULT, "outcome": outcome})

    assert response.status_code == 200
    assert response.json()["state"] == outcome
    assert seen[0]["outcome"] is RejectState(outcome)
    assert seen[0]["attempt_id"] == uuid.UUID(ATTEMPT_ID)


@pytest.mark.parametrize(
    ("use_case", "method", "path", "body"),
    [
        ("start_dispatch", "post", f"{REJECT}/dispatch-start", START),
        ("record_dispatch_result", "post", f"{REJECT}/dispatch-result", RESULT),
    ],
)
def test_unknown_commit_of_a_dispatch_step_is_never_an_authorisation(
    api: TestClient,
    monkeypatch: pytest.MonkeyPatch,
    use_case: str,
    method: str,
    path: str,
    body: dict[str, object],
) -> None:
    def unknown(*args: object, **kwargs: object) -> None:
        raise DatabaseCommitOutcomeUnknownError()

    monkeypatch.setattr(reject_dispatch, use_case, unknown)

    response = getattr(api, method)(path, json=body)

    assert response.status_code == 500
    assert response.json()["error_code"] == "commit_outcome_unknown"
    # No "authorised" at all: the client may not call the driver on this answer.
    assert "authorised" not in response.json()


def test_history_setting_is_read_and_changed(
    api: TestClient, monkeypatch: pytest.MonkeyPatch
) -> None:
    changes: list[bool] = []

    def change(database: object, *, enabled: bool) -> history_setting.HistorySetting:
        changes.append(enabled)
        return history_setting.HistorySetting(enabled=enabled, changed_at=NOW)

    monkeypatch.setattr(
        history_setting,
        "get_history_setting",
        lambda database: history_setting.HistorySetting(enabled=True, changed_at=None),
    )
    monkeypatch.setattr(history_setting, "set_history_setting", change)

    assert api.get(HISTORY).json() == {"enabled": True, "changed_at": None}
    assert api.put(HISTORY, json={"enabled": False}).json() == {
        "enabled": False,
        "changed_at": "2026-01-02T03:04:05Z",
    }
    assert changes == [False]


def test_history_is_on_by_default() -> None:
    assert history_setting.HISTORY_ENABLED_BY_DEFAULT is True


# --- unknown commit outcome: reconciliation by event ID ----------------------


def _event(**changes: object) -> ScanEvent:
    values: dict[str, object] = {
        "source_event_id": uuid.UUID(EVENT_ID),
        "product_id": uuid.UUID(PRODUCT_ID),
        "batch_id": uuid.UUID(BATCH_ID),
        "barcode": SYNTHETIC_BARCODE,
        "camera_score": Decimal("90"),
        "camera_count": 12,
        "captured_at": NOW,
    }
    values.update(changes)
    return ScanEvent.create(**values)


class _StubDatabase:
    """Commit outcome unknown on every transaction; `receipt` is what a lookup finds."""

    def __init__(self, receipt: object = None, lookup_error: Exception | None = None) -> None:
        self.receipt = receipt
        self.lookup_error = lookup_error
        self.lookups = 0

    @contextmanager
    def transaction(self) -> Iterator[object]:
        yield object()
        raise DatabaseCommitOutcomeUnknownError()

    @contextmanager
    def session(self) -> Iterator[object]:
        if self.lookup_error is not None:
            raise self.lookup_error
        self.lookups += 1
        yield SimpleNamespace(get=lambda model, key: self.receipt)


def _receipt(event: ScanEvent, version: int = SCAN_EVENT_FINGERPRINT_VERSION) -> object:
    return SimpleNamespace(fingerprint_version=version, fingerprint=event.fingerprint(), station_id=None)


@pytest.fixture
def processing_succeeds(monkeypatch: pytest.MonkeyPatch) -> None:
    # What the unconfirmed attempt computed: it must never be what is returned.
    monkeypatch.setattr(
        scan_events, "process_in_transaction", lambda session, event, **kwargs: _processed(ScanResult.PASS)
    )


def test_unknown_outcome_with_a_committed_event_returns_what_is_stored(
    processing_succeeds: None, monkeypatch: pytest.MonkeyPatch
) -> None:
    stored = _processed(ScanResult.RED)
    monkeypatch.setattr(scan_events, "_load", lambda session, source_event_id, replayed: stored)
    database = _StubDatabase(receipt=_receipt(_event()))

    processed = scan_events.process_scan_event(database, _event())  # type: ignore[arg-type]

    assert processed is stored
    assert database.lookups == 1


def test_unknown_outcome_without_a_receipt_stays_unknown(processing_succeeds: None) -> None:
    # Not finding the receipt is not proof that the commit did not happen, and
    # the computed PASS is not returned.
    database = _StubDatabase(receipt=None)

    with pytest.raises(DatabaseCommitOutcomeUnknownError):
        scan_events.process_scan_event(database, _event())  # type: ignore[arg-type]

    assert database.lookups == 1


def test_unknown_outcome_stays_unknown_when_the_lookup_fails(processing_succeeds: None) -> None:
    database = _StubDatabase(lookup_error=DatabaseUnavailableError())

    with pytest.raises(DatabaseCommitOutcomeUnknownError):
        scan_events.process_scan_event(database, _event())  # type: ignore[arg-type]


@pytest.mark.parametrize(
    "stored",
    [
        _receipt(_event(barcode="SYNTHETIC_OTHER_BARCODE")),
        _receipt(_event(captured_at=datetime(2027, 1, 1, tzinfo=UTC))),
        # The same ID recorded as a Phase 1.1D observation.
        SimpleNamespace(fingerprint_version=1, fingerprint=_event().observation.fingerprint(), station_id=None),
    ],
)
def test_unknown_outcome_with_another_content_under_the_same_id_is_a_conflict(
    processing_succeeds: None, stored: object
) -> None:
    database = _StubDatabase(receipt=stored)

    with pytest.raises(IdempotencyConflictError):
        scan_events.process_scan_event(database, _event())  # type: ignore[arg-type]


def test_known_failures_are_not_reconciled(monkeypatch: pytest.MonkeyPatch) -> None:
    def fail(session: object, event: ScanEvent, **kwargs: object) -> None:
        raise ProductContextNotUsableError()

    monkeypatch.setattr(scan_events, "process_in_transaction", fail)
    database = _StubDatabase(receipt=_receipt(_event()))

    with pytest.raises(ProductContextNotUsableError):
        scan_events.process_scan_event(database, _event())  # type: ignore[arg-type]

    assert database.lookups == 0
