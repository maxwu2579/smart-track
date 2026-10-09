"""Composition root: builds the FastAPI application.

Run locally from the `backend` directory with:  python -m app.main
"""

import logging
import sys
from collections.abc import AsyncIterator
from contextlib import asynccontextmanager

import uvicorn
from fastapi import FastAPI

from app import __version__
from app.api.errors import ErrorResponse, register_error_handlers
from app.api.middleware import RequestContextMiddleware
from app.api.router import api_v1_router
from app.config import ConfigurationError, Settings, load_settings
from app.infrastructure.logging_setup import configure_logging

logger = logging.getLogger("smarttrack.app")


def create_app(settings: Settings | None = None) -> FastAPI:
    settings = settings or load_settings()
    # Outside production the log also says where an exception was raised.
    # No environment logs exception messages; see JsonFormatter.
    configure_logging(settings.log_level, include_stack=not settings.is_production)

    @asynccontextmanager
    async def lifespan(app: FastAPI) -> AsyncIterator[None]:
        logger.info(
            "Backend starting",
            extra={"fields": {"environment": settings.environment, "version": __version__}},
        )
        yield
        logger.info("Backend stopped")

    app = FastAPI(
        title="Smart Track V2 Backend",
        version=__version__,
        lifespan=lifespan,
        docs_url=None if settings.is_production else "/docs",
        redoc_url=None,
        openapi_url=None if settings.is_production else "/openapi.json",
        responses={422: {"model": ErrorResponse}, 500: {"model": ErrorResponse}},
    )
    app.state.settings = settings
    app.add_middleware(RequestContextMiddleware)
    register_error_handlers(app)
    app.include_router(api_v1_router)
    return app


def main() -> None:
    try:
        settings = load_settings()
    except ConfigurationError as exc:
        print(exc, file=sys.stderr)
        raise SystemExit(2) from None
    # log_config=None keeps uvicorn's own messages on the JSON root handler.
    # Its access log is off: RequestContextMiddleware logs the route template instead.
    uvicorn.run(
        create_app(settings),
        host=settings.host,
        port=settings.port,
        log_config=None,
        access_log=False,
    )


if __name__ == "__main__":
    main()
