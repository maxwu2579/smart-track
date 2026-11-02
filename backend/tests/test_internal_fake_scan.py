"""The internal Fake-only scan observation endpoint, checked without PostgreSQL.

Where it is offered and to whom, request validation, and how an unknown commit
outcome is handled. Storage, uniqueness and concurrency against a real server
are in test_scan_observations_integration.py.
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

from app.application import scan_observations as use_cases
from app.config import ConfigurationError, Settings, load_settings
from app.domain.scan_observation import FINGERPRINT_VERSION, BarcodeClaim, ScanObservation
from app.infrastructure.database import (
    DatabaseCommitOutcomeUnknownError,
    DatabaseTransactionError,
    DatabaseUnavailableError,
)
from tests.conftest import loopback_client
from tests.database_support import DB_PASSWORD, unreachable_database_url

SYNTHETIC_BARCODE = "SYNTHETIC_BARCODE_VALUE_8a4f"
EVENT_ID = "00000000-0000-4000-8000-0000000000e1"
PRODUCT_ID = "00000000-0000-4000-8000-0000000000a1"
BATCH_ID = "00000000-0000-4000-8000-0000000000b1"
PROFILE_ID = "00000000-0000-4000-8000-0000000000c1"
OBSERVATIONS = "/api/v1/internal/fake/scan-observations"
RECEIPT = f"{OBSERVATIONS}/{EVENT_ID}"

BODY: dict[str, object] = {
    "source_event_id": EVENT_ID,
    "product_id": PRODUCT_ID,
    "batch_id": BATCH_ID,
    "barcode": SYNTHETIC_BARCODE,
    "camera_score": 90,
    "camera_count": 12,
}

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


# --- the mode is opt-in and never available in production --------------------


def test_mode_is_off_by_default_and_the_routes_do_not_exist(app: FastAPI) -> None:
    assert Settings(_env_file=None, environment="development").internal_fake_scan_enabled is False

    with loopback_client(app) as client:
        assert client.post(OBSERVATIONS, json=BODY).status_code == 404
        assert client.get(RECEIPT).status_code == 404
        assert "/internal/fake" not in client.get("/openapi.json").text


@pytest.mark.parametrize("environment", ["development", "test"])
def test_mode_can_be_enabled_in_development_and_test(
    make_app: Callable[..., FastAPI], environment: str
) -> None:
    app = make_app(environment=environment, internal_fake_scan_enabled=True)

    with loopback_client(app) as client:
        # Past routing and the loopback check: only the database is missing.
        assert client.post(OBSERVATIONS, json=BODY).status_code == 503
        assert client.get(RECEIPT).status_code == 503


def test_production_configuration_rejects_the_mode() -> None:
    with pytest.raises(ConfigurationError, match="internal_fake_scan_enabled cannot be true"):
        load_settings(
            _env_file=None,
            environment="production",
            installation_id="synthetic-installation",
            internal_fake_scan_enabled=True,
        )


def test_production_rejects_the_mode_from_the_environment(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("SMARTTRACK_ENVIRONMENT", "production")
    monkeypatch.setenv("SMARTTRACK_INSTALLATION_ID", "synthetic-installation")
    monkeypatch.setenv("SMARTTRACK_INTERNAL_FAKE_SCAN_ENABLED", "true")

    with pytest.raises(ConfigurationError, match="internal_fake_scan_enabled cannot be true"):
        load_settings(_env_file=None)


def test_production_startup_stops_before_anything_listens(monkeypatch: pytest.MonkeyPatch) -> None:
    import app.main as main_module

    started: list[object] = []
    monkeypatch.setattr(main_module.uvicorn, "run", lambda *a, **k: started.append((a, k)))
    monkeypatch.setattr(
        main_module,
        "load_settings",
        lambda: load_settings(
            _env_file=None,
            environment="production",
            installation_id="synthetic-installation",
            internal_fake_scan_enabled=True,
        ),
    )

    with pytest.raises(SystemExit) as excinfo:
        main_module.main()

    assert excinfo.value.code == 2
    assert started == []


def test_production_application_never_mounts_the_routes(make_app: Callable[..., FastAPI]) -> None:
    # Even with settings that got past validation some other way, the
    # composition root does not mount the router in production.
    settings = Settings(
        _env_file=None,
        environment="production",
        installation_id="synthetic-installation",
        database_url=unreachable_database_url(),
    )
    forced = settings.model_copy(update={"internal_fake_scan_enabled": True})
    assert forced.is_production and forced.internal_fake_scan_enabled

    from app.main import create_app

    app = create_app(forced)

    for client in (loopback_client(app), _remote(app, SPOOFED_HEADERS)):
        with client:
            assert client.post(OBSERVATIONS, json=BODY).status_code == 404
            assert client.get(RECEIPT).status_code == 404
            assert client.get("/api/v1/health").status_code == 200


def test_enabled_mode_still_requires_a_loopback_bind_address() -> None:
    for host in ("0.0.0.0", "192.168.1.20", "localhost", "::"):
        with pytest.raises(ConfigurationError, match="host must be a loopback IP address"):
            load_settings(
                _env_file=None, environment="development", host=host, internal_fake_scan_enabled=True
            )


# --- loopback connections only ----------------------------------------------


@pytest.mark.parametrize(
    ("peer", "local"),
    [
        (("192.168.1.50", 40000), "192.168.1.20"),
        (("10.0.0.7", 40000), "10.0.0.2"),
        (("192.168.1.20", 40000), "192.168.1.20"),
        (("127.0.0.1", 40000), "192.168.1.20"),
        (("192.168.1.50", 40000), "127.0.0.1"),
        (("127.0.0.1", 40000), "0.0.0.0"),
        (None, "127.0.0.1"),
        (("testclient", 50000), "127.0.0.1"),
        (("localhost", 40000), "localhost"),
    ],
)
def test_non_loopback_connection_is_refused(
    fake_app: FastAPI, peer: tuple[str, int] | None, local: str
) -> None:
    with TestClient(fake_app, base_url=f"http://{local}:8000", client=peer) as client:  # type: ignore[arg-type]
        responses = [client.post(OBSERVATIONS, json=BODY), client.get(RECEIPT)]

    for response in responses:
        assert response.status_code == 403
        assert response.json()["error_code"] == "forbidden"


def test_headers_cannot_make_a_remote_request_look_local(fake_app: FastAPI) -> None:
    with _remote(fake_app, SPOOFED_HEADERS) as client:
        assert client.post(OBSERVATIONS, json=BODY).status_code == 403
        assert client.get(RECEIPT).status_code == 403


def test_forwarding_headers_are_refused_even_when_a_server_trusts_them(fake_app: FastAPI) -> None:
    trusting_server = ProxyHeadersMiddleware(fake_app, trusted_hosts="*")

    with _remote(trusting_server, SPOOFED_HEADERS) as client:
        assert client.post(OBSERVATIONS, json=BODY).status_code == 403
        assert client.get(RECEIPT).status_code == 403


def test_refusal_comes_before_validation_and_before_the_database(
    fake_app: FastAPI, monkeypatch: pytest.MonkeyPatch
) -> None:
    def must_not_run(*args: object, **kwargs: object) -> None:
        raise AssertionError("a use case ran for a refused request")

    monkeypatch.setattr(use_cases, "record_observation", must_not_run)
    monkeypatch.setattr(use_cases, "get_receipt", must_not_run)

    with _remote(fake_app) as client:
        responses = [
            client.post(OBSERVATIONS, json=BODY),
            client.post(OBSERVATIONS, json={}),
            client.get(f"{OBSERVATIONS}/not-a-uuid"),
        ]

    assert [response.status_code for response in responses] == [403] * 3
    assert fake_app.state.database.engine.pool.checkedout() == 0


def test_plain_test_client_is_not_a_loopback_connection(fake_app: FastAPI) -> None:
    with TestClient(fake_app) as client:
        assert client.post(OBSERVATIONS, json=BODY).status_code == 403


# --- request validation -----------------------------------------------------


@pytest.mark.parametrize(
    "body",
    [
        {},
        _without("source_event_id"),
        _without("product_id"),
        _without("barcode"),
        _without("camera_score"),
        _without("camera_count"),
        _body(source_event_id="not-a-uuid"),
        _body(source_event_id=None),
        _body(product_id=None),
        _body(product_id="not-a-uuid"),
        _body(batch_id="not-a-uuid"),
        _body(barcode=None),
        _body(barcode=12),
        _body(barcode="x" * 257),
        _body(barcode="😀" * 257),
        _body(barcode="   "),
        _body(barcode="\t"),
        _body(barcode="A\x00B"),
        _body(camera_score=None),
        _body(camera_score=True),
        _body(camera_score="high"),
        _body(camera_score=1e20),
        _body(camera_count=None),
        _body(camera_count="12"),
        _body(camera_count=1.5),
        _body(camera_count=-1),
        _body(camera_count=True),
        # Nothing but the observation can be supplied: no result, no status, no
        # fingerprint, no claim, no profile.
        _body(status="PASS"),
        _body(barcode_claim="FIRST_OCCURRENCE"),
        _body(fingerprint="0" * 64),
        _body(profile_version_id=PROFILE_ID),
        _body(reject=False),
    ],
)
def test_invalid_observation_is_rejected_before_the_database(
    api: TestClient, fake_app: FastAPI, body: dict[str, object]
) -> None:
    response = api.post(OBSERVATIONS, json=body)

    # 422, not the 503 a request reaching the unreachable database would get.
    assert response.status_code == 422
    assert response.json()["error_code"] == "validation_error"
    assert fake_app.state.database.engine.pool.checkedout() == 0


def test_lone_surrogate_is_rejected(api: TestClient) -> None:
    raw = (
        f'{{"source_event_id":"{EVENT_ID}","product_id":"{PRODUCT_ID}",'
        '"barcode":"A\\ud800","camera_score":90,"camera_count":12}'
    )

    response = api.post(OBSERVATIONS, content=raw, headers={"Content-Type": "application/json"})

    assert response.status_code == 422


@pytest.mark.parametrize(
    "barcode", ["x" * 256, "😀" * 256, "é" * 128, "", " A1 ", "abc", "0012", "\x1b[0m"]
)
def test_valid_barcode_text_gets_past_validation(api: TestClient, barcode: str) -> None:
    # 503 is the unreachable database: the request was accepted as an observation.
    assert api.post(OBSERVATIONS, json=_body(barcode=barcode)).status_code == 503


def test_batch_is_optional(api: TestClient) -> None:
    assert api.post(OBSERVATIONS, json=_without("batch_id")).status_code == 503
    assert api.post(OBSERVATIONS, json=_body(batch_id=None)).status_code == 503


def test_validation_error_does_not_echo_the_barcode(api: TestClient) -> None:
    for body in (
        _body(barcode=SYNTHETIC_BARCODE * 20),
        _body(barcode=SYNTHETIC_BARCODE + "\x00"),
        _body(camera_count="x"),
        _body(**{SYNTHETIC_BARCODE: 1}),
    ):
        response = api.post(OBSERVATIONS, json=body)

        assert response.status_code == 422
        assert SYNTHETIC_BARCODE not in response.json()["message"]
        assert all(SYNTHETIC_BARCODE not in d["message"] for d in response.json()["details"])


def test_whitespace_only_text_is_reported_as_undecided(api: TestClient) -> None:
    response = api.post(OBSERVATIONS, json=_body(barcode="   "))

    assert response.status_code == 422
    assert response.json()["details"] == [
        {
            "field": "body.barcode",
            "message": "whitespace-only text is not classified yet (pending decision P-09) and is"
            " not accepted",
        }
    ]


def test_receipt_identifier_must_be_a_uuid(api: TestClient) -> None:
    assert api.get(f"{OBSERVATIONS}/not-a-uuid").status_code == 422


def test_there_is_no_update_delete_or_listing(api: TestClient) -> None:
    for method, path in (
        ("put", RECEIPT),
        ("patch", RECEIPT),
        ("delete", RECEIPT),
        ("post", RECEIPT),
        ("get", OBSERVATIONS),
        ("delete", OBSERVATIONS),
    ):
        assert getattr(api, method)(path).status_code == 405
    # Nothing exposes the Barcode store or searches receipts by Barcode.
    for path in (
        "/api/v1/internal/fake/barcodes",
        "/api/v1/internal/fake/global-barcodes",
        "/api/v1/barcodes",
    ):
        assert api.get(path).status_code == 404
    # The station API (revision 0009) submits scan events; it has no listing either.
    assert api.get("/api/v1/scan-events").status_code == 405


# --- database not usable ----------------------------------------------------


def test_unreachable_database_is_503_without_details(api: TestClient) -> None:
    for response in (api.post(OBSERVATIONS, json=BODY), api.get(RECEIPT)):
        assert response.status_code == 503
        assert response.json()["message"] == "The database is not available."
        for forbidden in (DB_PASSWORD, "synthetic_user", SYNTHETIC_BARCODE):
            assert forbidden not in response.text


# --- outcomes of the use case, as HTTP --------------------------------------


def _recorded(*, replayed: bool, claim: BarcodeClaim) -> use_cases.RecordedObservation:
    return use_cases.RecordedObservation(
        source_event_id=uuid.UUID(EVENT_ID),
        barcode_claim=claim,
        product_id=uuid.UUID(PRODUCT_ID),
        profile_version_id=uuid.UUID(PROFILE_ID),
        batch_id=uuid.UUID(BATCH_ID),
        recorded_at=datetime(2026, 1, 2, 3, 4, 5, tzinfo=UTC),
        replayed=replayed,
    )


def test_new_event_is_201_and_a_replay_is_200_with_the_same_receipt(
    api: TestClient, monkeypatch: pytest.MonkeyPatch
) -> None:
    seen: list[ScanObservation] = []
    answers = [
        _recorded(replayed=False, claim=BarcodeClaim.FIRST_OCCURRENCE),
        _recorded(replayed=True, claim=BarcodeClaim.FIRST_OCCURRENCE),
    ]

    def record(database: object, observation: ScanObservation) -> use_cases.RecordedObservation:
        seen.append(observation)
        return answers[len(seen) - 1]

    monkeypatch.setattr(use_cases, "record_observation", record)

    first = api.post(OBSERVATIONS, json=BODY)
    again = api.post(OBSERVATIONS, json=BODY)

    assert (first.status_code, again.status_code) == (201, 200)
    assert first.json() == {
        "source_event_id": EVENT_ID,
        "barcode_claim": "FIRST_OCCURRENCE",
        "product_id": PRODUCT_ID,
        "profile_version_id": PROFILE_ID,
        "batch_id": BATCH_ID,
        "recorded_at": "2026-01-02T03:04:05Z",
        "replayed": False,
    }
    assert again.json() == {**first.json(), "replayed": True}
    # The Barcode reached the use case exactly as sent, and is not in the response.
    assert seen[0].barcode == SYNTHETIC_BARCODE
    assert seen[0].camera_score == Decimal("90")
    assert SYNTHETIC_BARCODE not in first.text


def test_response_claims_no_scan_result(api: TestClient, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(
        use_cases,
        "record_observation",
        lambda database, observation: _recorded(replayed=False, claim=BarcodeClaim.DUPLICATE),
    )

    body = api.post(OBSERVATIONS, json=BODY).json()

    # No status, colour, reason, score judgement or Reject information.
    assert set(body) == {
        "source_event_id",
        "barcode_claim",
        "product_id",
        "profile_version_id",
        "batch_id",
        "recorded_at",
        "replayed",
    }
    for word in ("PASS", "RED", "LOW_SCORE", "COUNT_TOO_SHORT", "NO_READ", "reject", "M420"):
        assert word not in str(body)


@pytest.mark.parametrize(
    ("error", "status_code", "error_code"),
    [
        (use_cases.IdempotencyConflictError, 409, "idempotency_conflict"),
        (use_cases.ProductContextNotUsableError, 409, "product_context_not_usable"),
        (use_cases.ProductNotFoundError, 404, "not_found"),
        (use_cases.BatchNotFoundError, 404, "not_found"),
        (use_cases.ProductFactoryMismatchError, 409, "product_factory_mismatch"),
        (DatabaseTransactionError, 500, "internal_error"),
        (DatabaseUnavailableError, 503, "service_unavailable"),
    ],
)
def test_refusals_and_known_failures(
    fake_app: FastAPI,
    monkeypatch: pytest.MonkeyPatch,
    error: type[Exception],
    status_code: int,
    error_code: str,
) -> None:
    def fail(*args: object, **kwargs: object) -> None:
        raise error()

    monkeypatch.setattr(use_cases, "record_observation", fail)

    with TestClient(
        fake_app,
        base_url="http://127.0.0.1:8000",
        client=("127.0.0.1", 50000),
        raise_server_exceptions=False,
    ) as client:
        response = client.post(OBSERVATIONS, json=BODY)

    assert response.status_code == status_code
    assert response.json()["error_code"] == error_code
    assert SYNTHETIC_BARCODE not in response.text


def test_missing_receipt_is_404(api: TestClient, monkeypatch: pytest.MonkeyPatch) -> None:
    def missing(*args: object, **kwargs: object) -> None:
        raise use_cases.EventReceiptNotFoundError()

    monkeypatch.setattr(use_cases, "get_receipt", missing)

    response = api.get(RECEIPT)

    assert response.status_code == 404
    assert response.json()["message"] == "No receipt is recorded for this source event ID."


def test_unknown_commit_outcome_is_not_reported_as_a_failure_to_save(
    api: TestClient, monkeypatch: pytest.MonkeyPatch
) -> None:
    def unknown(*args: object, **kwargs: object) -> None:
        raise DatabaseCommitOutcomeUnknownError()

    monkeypatch.setattr(use_cases, "record_observation", unknown)

    response = api.post(OBSERVATIONS, json=BODY)

    assert response.status_code == 500
    assert response.json()["error_code"] == "commit_outcome_unknown"
    message = response.json()["message"]
    assert "not known whether the observation was recorded" in message
    assert "same source_event_id" in message
    assert "do not use a new ID" in message
    for wrong in ("not saved", "failed", "rolled back"):
        assert wrong not in message.lower()


# --- unknown commit outcome: reconciliation by event ID ----------------------


class _StubDatabase:
    """Commit outcome unknown on every transaction; `receipt` is what a lookup finds."""

    def __init__(self, receipt: object = None, lookup_error: Exception | None = None) -> None:
        self.receipt = receipt
        self.lookup_error = lookup_error
        self.lookups: list[uuid.UUID] = []

    @contextmanager
    def transaction(self) -> Iterator[object]:
        yield object()
        raise DatabaseCommitOutcomeUnknownError()

    @contextmanager
    def session(self) -> Iterator[object]:
        if self.lookup_error is not None:
            raise self.lookup_error
        yield SimpleNamespace(get=self._get)

    def _get(self, model: object, source_event_id: uuid.UUID) -> object:
        self.lookups.append(source_event_id)
        return self.receipt


def _observation(**changes: object) -> ScanObservation:
    values: dict[str, object] = {
        "source_event_id": uuid.UUID(EVENT_ID),
        "product_id": uuid.UUID(PRODUCT_ID),
        "batch_id": uuid.UUID(BATCH_ID),
        "barcode": SYNTHETIC_BARCODE,
        "camera_score": Decimal("90"),
        "camera_count": 12,
    }
    values.update(changes)
    return ScanObservation.create(**values)


def _stored_receipt(observation: ScanObservation, version: int = FINGERPRINT_VERSION) -> object:
    return SimpleNamespace(
        source_event_id=observation.source_event_id,
        fingerprint_version=version,
        fingerprint=observation.fingerprint(),
        product_id=observation.product_id,
        profile_version_id=uuid.UUID(PROFILE_ID),
        station_id=None,
        batch_id=observation.batch_id,
        barcode_claim="FIRST_OCCURRENCE",
        created_at=datetime(2026, 1, 2, 3, 4, 5, tzinfo=UTC),
    )


@pytest.fixture
def claim_succeeds(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(
        use_cases,
        "claim_in_transaction",
        lambda session, observation: _recorded(replayed=False, claim=BarcodeClaim.DUPLICATE),
    )


def test_unknown_outcome_with_a_committed_receipt_returns_the_committed_result(
    claim_succeeds: None,
) -> None:
    observation = _observation()
    database = _StubDatabase(receipt=_stored_receipt(observation))

    recorded = use_cases.record_observation(database, observation)  # type: ignore[arg-type]

    # What the database holds, not what the unconfirmed attempt computed.
    assert recorded.barcode_claim is BarcodeClaim.FIRST_OCCURRENCE
    assert recorded.source_event_id == observation.source_event_id
    assert database.lookups == [observation.source_event_id]


def test_unknown_outcome_without_a_receipt_stays_unknown(claim_succeeds: None) -> None:
    # Not finding the receipt is not proof that the commit did not happen.
    database = _StubDatabase(receipt=None)

    with pytest.raises(DatabaseCommitOutcomeUnknownError):
        use_cases.record_observation(database, _observation())  # type: ignore[arg-type]

    assert len(database.lookups) == 1


def test_unknown_outcome_stays_unknown_when_the_lookup_fails(claim_succeeds: None) -> None:
    database = _StubDatabase(lookup_error=DatabaseUnavailableError())

    with pytest.raises(DatabaseCommitOutcomeUnknownError):
        use_cases.record_observation(database, _observation())  # type: ignore[arg-type]


@pytest.mark.parametrize(
    "stored",
    [
        _stored_receipt(_observation(barcode="SYNTHETIC_OTHER_BARCODE")),
        _stored_receipt(_observation(), version=FINGERPRINT_VERSION + 1),
    ],
)
def test_unknown_outcome_with_another_content_under_the_same_id_is_a_conflict(
    claim_succeeds: None, stored: object
) -> None:
    database = _StubDatabase(receipt=stored)

    with pytest.raises(use_cases.IdempotencyConflictError):
        use_cases.record_observation(database, _observation())  # type: ignore[arg-type]


def test_known_failures_are_not_reconciled(monkeypatch: pytest.MonkeyPatch) -> None:
    def fail(session: object, observation: ScanObservation) -> None:
        raise use_cases.ProductContextNotUsableError()

    monkeypatch.setattr(use_cases, "claim_in_transaction", fail)
    database = _StubDatabase(receipt=_stored_receipt(_observation()))

    with pytest.raises(use_cases.ProductContextNotUsableError):
        use_cases.record_observation(database, _observation())  # type: ignore[arg-type]

    assert database.lookups == []
