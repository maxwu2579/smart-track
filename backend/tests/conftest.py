import os
from collections.abc import Callable, Iterator

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient
from pydantic import BaseModel

from app.config import Settings
from app.main import create_app

# Synthetic values that must never reach an HTTP response or a log line.
SECRET_IN_EXCEPTION = "SYNTHETIC_EXC_SECRET_7f3a"
SECRET_IN_CAUSE = "SYNTHETIC_CAUSE_SECRET_91bc"
SECRET_IN_BODY = "SYNTHETIC_BODY_PASSWORD_55de"
SECRET_IN_HEADER = "SYNTHETIC_BEARER_TOKEN_c0ffee"


class _Login(BaseModel):
    username: str
    password: str


@pytest.fixture(autouse=True)
def _isolated_environment(monkeypatch: pytest.MonkeyPatch) -> None:
    """Tests never read the developer's real SMARTTRACK_* variables."""
    for name in list(os.environ):
        if name.upper().startswith("SMARTTRACK_"):
            monkeypatch.delenv(name)


def _add_synthetic_routes(app: FastAPI) -> None:
    """Routes that exist only to exercise the error handling paths."""

    @app.get("/api/v1/_test/boom")
    async def boom() -> None:
        try:
            raise ValueError(f"postgresql://synthetic_user:{SECRET_IN_CAUSE}@db.invalid/synthetic")
        except ValueError as cause:
            raise RuntimeError(f"login failed, password={SECRET_IN_EXCEPTION}") from cause

    @app.post("/api/v1/_test/boom-with-body")
    async def boom_with_body(login: _Login) -> None:
        raise RuntimeError(f"could not process credentials for {login.username}: {login.password}")

    @app.get("/api/v1/_test/items/{item_id}")
    async def get_item(item_id: int) -> dict[str, int]:
        return {"item_id": item_id}


@pytest.fixture
def make_app() -> Callable[..., FastAPI]:
    def _make(**settings: object) -> FastAPI:
        settings.setdefault("environment", "test")
        app = create_app(Settings(_env_file=None, **settings))
        _add_synthetic_routes(app)
        return app

    return _make


@pytest.fixture
def app(make_app: Callable[..., FastAPI]) -> FastAPI:
    return make_app()


@pytest.fixture
def client(app: FastAPI) -> Iterator[TestClient]:
    with TestClient(app) as test_client:
        yield test_client
