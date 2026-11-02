"""The unauthenticated configuration endpoints are reachable from this machine only.

Two independent protections, both tested here without opening any socket:

- configuration: in development and test the bind address must be a loopback IP;
- every request: the connection itself must be loopback at both ends, whatever
  address the server was started on and whatever the request headers claim.

In production the configuration router is not mounted at all.
"""

from collections.abc import Callable

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient
from uvicorn.middleware.proxy_headers import ProxyHeadersMiddleware

import app.main as main_module
from app.application import product_configuration as use_cases
from app.config import ConfigurationError, Settings, is_loopback_address, load_settings
from tests.conftest import loopback_client
from tests.database_support import unreachable_database_url

PRODUCT_ID = "00000000-0000-4000-8000-000000000001"
FACTORY = {"code": "F1", "name": "Synthetic factory"}
PROFILE = {"min_camera_score": 30, "expected_camera_count": 12, "barcode_format": {}}

# (method, path, JSON body) for every configuration route.
CONFIGURATION_ROUTES = [
    ("GET", "/api/v1/factories", None),
    ("POST", "/api/v1/factories", FACTORY),
    ("GET", f"/api/v1/factories/{PRODUCT_ID}", None),
    ("GET", f"/api/v1/factories/{PRODUCT_ID}/products", None),
    ("POST", f"/api/v1/factories/{PRODUCT_ID}/products", {"code": "P1", "name": "Synthetic"}),
    ("GET", f"/api/v1/products/{PRODUCT_ID}", None),
    ("GET", f"/api/v1/products/{PRODUCT_ID}/barcode-profile", None),
    ("GET", f"/api/v1/products/{PRODUCT_ID}/barcode-profile-versions", None),
    ("GET", f"/api/v1/products/{PRODUCT_ID}/barcode-profile-versions/1", None),
    ("POST", f"/api/v1/products/{PRODUCT_ID}/barcode-profile-versions", PROFILE),
    # Batch routes (Phase 1.1C).
    ("POST", f"/api/v1/factories/{PRODUCT_ID}/batches", {"code": "B1"}),
    ("GET", f"/api/v1/factories/{PRODUCT_ID}/batches", None),
    ("GET", f"/api/v1/batches/{PRODUCT_ID}", None),
    ("PUT", f"/api/v1/batches/{PRODUCT_ID}/products/{PRODUCT_ID}", None),
    ("GET", f"/api/v1/batches/{PRODUCT_ID}/products", None),
    ("GET", f"/api/v1/products/{PRODUCT_ID}/batches", None),
]

LOOPBACK_HOSTS = ["127.0.0.1", "127.0.0.2", "127.255.255.254", "::1", "::ffff:127.0.0.1"]
UNSAFE_HOSTS = [
    "0.0.0.0",
    "::",
    "192.168.1.10",
    "192.168.0.1",
    "10.0.0.5",
    "172.16.0.1",
    "169.254.10.20",
    "100.64.0.1",
    "8.8.8.8",
    "fe80::1",
    "fd00::1",
    "2001:db8::1",
    "::ffff:192.168.1.10",
    "localhost",
    "my-pc.example.internal",
    "",
    " 127.0.0.1",
    "127.0.0.1 ",
    "127.0.0.1:8000",
    "[::1]",
    "127.1",
    "testclient",
]

SPOOFED_HEADERS = {
    "Host": "127.0.0.1:8000",
    "X-Forwarded-For": "127.0.0.1",
    "X-Forwarded-Host": "127.0.0.1",
    "X-Real-IP": "127.0.0.1",
    "Forwarded": "for=127.0.0.1;host=127.0.0.1",
}


@pytest.fixture
def configured_app(make_app: Callable[..., FastAPI]) -> FastAPI:
    # A database is configured, at an address where nothing listens. A request
    # that got past the loopback check would answer 503 or 422, never 403.
    return make_app(database_url=unreachable_database_url())


def _connection(
    app: object, *, peer: tuple[str, int] | None, local: str, headers: dict[str, str] | None = None
) -> TestClient:
    """An in-memory client for a connection from `peer`, accepted on address `local`."""
    host = f"[{local}]" if ":" in local else local
    return TestClient(app, base_url=f"http://{host}:8000", client=peer, headers=headers)  # type: ignore[arg-type]


# --- what counts as loopback -----------------------------------------------


@pytest.mark.parametrize("host", LOOPBACK_HOSTS)
def test_loopback_addresses_are_recognised(host: str) -> None:
    assert is_loopback_address(host)


@pytest.mark.parametrize("host", [*UNSAFE_HOSTS, None, 127, b"127.0.0.1"])
def test_everything_else_is_not_loopback(host: object) -> None:
    assert not is_loopback_address(host)


# --- configuration ---------------------------------------------------------


@pytest.mark.parametrize("environment", ["development", "test"])
@pytest.mark.parametrize("host", LOOPBACK_HOSTS)
def test_loopback_bind_address_is_accepted(environment: str, host: str) -> None:
    assert load_settings(_env_file=None, environment=environment, host=host).host == host


@pytest.mark.parametrize("environment", ["development", "test"])
@pytest.mark.parametrize("host", UNSAFE_HOSTS)
def test_non_loopback_bind_address_is_rejected(environment: str, host: str) -> None:
    with pytest.raises(ConfigurationError, match="host must be a loopback IP address"):
        load_settings(_env_file=None, environment=environment, host=host)


def test_unsafe_bind_address_from_the_environment_is_rejected(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("SMARTTRACK_ENVIRONMENT", "development")
    monkeypatch.setenv("SMARTTRACK_HOST", "0.0.0.0")

    with pytest.raises(ConfigurationError, match="host must be a loopback IP address"):
        load_settings(_env_file=None)


def test_default_bind_address_is_loopback() -> None:
    assert is_loopback_address(load_settings(_env_file=None, environment="development").host)


@pytest.mark.parametrize("host", UNSAFE_HOSTS)
def test_production_bind_address_must_be_loopback_too(host: str) -> None:
    # Same-machine deployment (revision 0009): plain HTTP with station credentials
    # must never be reachable from another computer.
    with pytest.raises(ConfigurationError, match="host must be a loopback IP address"):
        load_settings(_env_file=None, environment="production", installation_id="synthetic-installation", host=host)


def test_production_configuration_routes_need_a_local_station(make_app: Callable[..., FastAPI]) -> None:
    app = make_app(
        environment="production",
        installation_id="synthetic-installation",
        database_url=unreachable_database_url(),
    )

    for client, expected in (
        # Local, without a credential: 401. From the network: 403 before the credential is looked at.
        (loopback_client(app), 401),
        (_connection(app, peer=("192.168.1.50", 40000), local="192.168.1.20"), 403),
    ):
        with client:
            statuses = [
                client.request(method, path, json=body, headers={"Authorization": "Bearer stv2s_" + "A" * 43}).status_code
                if expected == 403
                else client.request(method, path, json=body).status_code
                for method, path, body in CONFIGURATION_ROUTES
            ]
            assert statuses == [expected] * len(CONFIGURATION_ROUTES)
            assert client.get("/api/v1/health").status_code == 200


# --- the start-up command --------------------------------------------------


def test_unsafe_bind_address_stops_startup_before_anything_listens(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    started: list[object] = []
    monkeypatch.setattr(main_module.uvicorn, "run", lambda *a, **k: started.append((a, k)))
    monkeypatch.setattr(
        main_module,
        "load_settings",
        lambda: load_settings(_env_file=None, environment="development", host="0.0.0.0"),
    )

    with pytest.raises(SystemExit) as excinfo:
        main_module.main()

    assert excinfo.value.code == 2
    assert started == []


def test_startup_binds_the_configured_loopback_address_and_ignores_forwarding_headers(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    started: list[dict[str, object]] = []
    monkeypatch.setattr(main_module.uvicorn, "run", lambda app, **k: started.append(k))
    monkeypatch.setattr(
        main_module, "load_settings", lambda: Settings(_env_file=None, environment="test")
    )

    main_module.main()

    assert started[0]["host"] == "127.0.0.1"
    # The peer address is the socket peer; no header may rewrite it.
    assert started[0]["proxy_headers"] is False


# --- every request ---------------------------------------------------------


def test_local_connection_reaches_the_configuration_routes(app: FastAPI) -> None:
    for local, peer in (("127.0.0.1", "127.0.0.1"), ("::1", "::1")):
        with _connection(app, peer=(peer, 50000), local=local) as client:
            statuses = [
                client.request(method, path, json=body).status_code
                for method, path, body in CONFIGURATION_ROUTES
            ]
        # Past the check: the only thing missing is a database (none is configured).
        assert statuses == [503] * len(CONFIGURATION_ROUTES)


@pytest.mark.parametrize(
    ("peer", "local"),
    [
        # Another machine, on a server that was bound to a LAN or wildcard
        # address (for example `uvicorn app.main:create_app --factory --host 0.0.0.0`).
        (("192.168.1.50", 40000), "192.168.1.20"),
        (("10.0.0.7", 40000), "10.0.0.2"),
        (("203.0.113.9", 40000), "192.168.1.20"),
        (("fe80::2", 40000), "fe80::1"),
        # This machine talking to its own LAN address.
        (("192.168.1.20", 40000), "192.168.1.20"),
        (("127.0.0.1", 40000), "192.168.1.20"),
        # A peer that is not loopback, whatever the local address is reported as.
        (("192.168.1.50", 40000), "127.0.0.1"),
        (("0.0.0.0", 40000), "127.0.0.1"),
        (("127.0.0.1", 40000), "0.0.0.0"),
        # Addresses that cannot be verified.
        (None, "127.0.0.1"),
        (("testclient", 50000), "127.0.0.1"),
        (("127.0.0.1", 40000), "testserver"),
        (("localhost", 40000), "localhost"),
    ],
)
def test_non_loopback_connection_is_refused_on_every_configuration_route(
    configured_app: FastAPI, peer: tuple[str, int] | None, local: str
) -> None:
    with _connection(configured_app, peer=peer, local=local) as client:
        responses = [
            client.request(method, path, json=body) for method, path, body in CONFIGURATION_ROUTES
        ]

    assert [response.status_code for response in responses] == [403] * len(CONFIGURATION_ROUTES)
    for response in responses:
        assert response.json() == {
            "error_code": "forbidden",
            "message": "Forbidden",
            "correlation_id": response.headers["X-Correlation-ID"],
        }


def test_headers_cannot_make_a_remote_request_look_local(configured_app: FastAPI) -> None:
    with _connection(
        configured_app, peer=("192.168.1.50", 40000), local="192.168.1.20", headers=SPOOFED_HEADERS
    ) as client:
        statuses = [
            client.request(method, path, json=body).status_code
            for method, path, body in CONFIGURATION_ROUTES
        ]

    assert statuses == [403] * len(CONFIGURATION_ROUTES)


def test_forwarding_headers_are_refused_even_when_a_server_trusts_them(
    configured_app: FastAPI,
) -> None:
    # A server started with forwarding headers trusted from anyone
    # (`--forwarded-allow-ips '*'`) lets a remote caller rewrite the peer address
    # to 127.0.0.1. The address the connection was accepted on cannot be rewritten.
    trusting_server = ProxyHeadersMiddleware(configured_app, trusted_hosts="*")

    with _connection(
        trusting_server, peer=("192.168.1.50", 40000), local="192.168.1.20", headers=SPOOFED_HEADERS
    ) as client:
        statuses = [
            client.request(method, path, json=body).status_code
            for method, path, body in CONFIGURATION_ROUTES
        ]

    assert statuses == [403] * len(CONFIGURATION_ROUTES)


def test_refusal_comes_before_validation_and_before_the_database(
    configured_app: FastAPI, monkeypatch: pytest.MonkeyPatch
) -> None:
    def must_not_run(*args: object, **kwargs: object) -> None:
        raise AssertionError("a use case ran for a refused request")

    for name in ("create_factory", "list_factories", "create_barcode_profile_version"):
        monkeypatch.setattr(use_cases, name, must_not_run)

    with _connection(configured_app, peer=("192.168.1.50", 40000), local="192.168.1.20") as client:
        responses = [
            client.get("/api/v1/factories"),
            client.post("/api/v1/factories", json=FACTORY),
            # Invalid bodies and identifiers: still 403, not 422.
            client.post("/api/v1/factories", json={"code": ""}),
            client.post(f"/api/v1/products/{PRODUCT_ID}/barcode-profile-versions", json={}),
            client.get("/api/v1/products/not-a-uuid"),
        ]

    assert [response.status_code for response in responses] == [403] * len(responses)
    assert configured_app.state.database.engine.pool.checkedout() == 0


def test_refusal_is_the_same_without_a_database(app: FastAPI) -> None:
    with _connection(app, peer=("192.168.1.50", 40000), local="192.168.1.20") as client:
        assert client.get("/api/v1/factories").status_code == 403


def test_plain_test_client_is_not_a_loopback_connection(client: TestClient) -> None:
    # The default in-memory client ("testclient" -> "testserver") is treated like
    # any other unverifiable connection.
    assert client.get("/api/v1/factories").status_code == 403


def test_health_endpoints_are_not_affected(app: FastAPI) -> None:
    with _connection(app, peer=("192.168.1.50", 40000), local="192.168.1.20") as client:
        assert client.get("/api/v1/health").status_code == 200
        assert client.get("/api/v1/health/ready").status_code == 503
