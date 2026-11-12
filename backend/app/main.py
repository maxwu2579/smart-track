"""Composition root: builds the FastAPI application.

Run locally from the `backend` directory with:  python -m app.main
"""

import logging
import sys
from collections.abc import AsyncIterator
from contextlib import asynccontextmanager
from typing import Any

import uvicorn
from fastapi import Depends, FastAPI

from app import __version__
from app.api.errors import ErrorResponse, register_error_handlers
from app.api import (
    accounts,
    audit,
    batches,
    custom_fields,
    export_templates,
    factory_settings,
    history,
    internal_fake_scan,
    internal_fake_scan_events,
    license,
    product_configuration,
    production_data,
    role_features,
    sap_mappings,
    station_api,
    station_auth,
)
from app.api.middleware import RequestContextMiddleware
from app.api.router import API_V1_PREFIX, api_v1_router
from app.application import accounts as account_operations
from app.application.sap_import import SapImportWorker
from app.config import ConfigurationError, Settings, load_settings
from app.domain import builtin_super
from app.infrastructure.database import Database
from app.infrastructure.logging_setup import configure_logging

logger = logging.getLogger("smarttrack.app")


def _backup_function(instance: Any, database: Database | None):  # type: ignore[no-untyped-def]
    """The backup taken before production data is cleared: `<instance>/backups/<UTC time>-before-clear`."""

    def backup() -> str:
        from datetime import UTC, datetime  # noqa: PLC0415

        from app.ops.backup import create_backup  # noqa: PLC0415

        if database is None:
            raise RuntimeError("no database")
        name = datetime.now(UTC).strftime("%Y%m%dT%H%M%S%fZ") + "-before-clear"
        # `serve` already holds the instance's operation lock; create_backup takes none itself.
        create_backup(instance, database, instance.root / "backups" / name, allow_other_sessions=True)
        return name

    return backup


def create_app(settings: Settings | None = None, *, instance: Any = None) -> FastAPI:
    """Build the application.

    `instance` is the same-machine installation (app.ops.instance.Instance) when the management command
    `serve` runs the backend. Only then does the picklist folder import run in the background and can
    the backend take a database backup itself (before clearing production data); development and tests
    have no instance.
    """
    settings = settings or load_settings()
    # Outside production the log also says where an exception was raised.
    # No environment logs exception messages; see JsonFormatter.
    configure_logging(settings.log_level, include_stack=not settings.is_production)

    # The application owns the one Database (engine and pool) for its lifetime.
    # Building it opens no connection, so startup and liveness do not depend on
    # PostgreSQL being reachable. Startup never migrates the database.
    database = Database(settings.database_url) if settings.database_url else None

    @asynccontextmanager
    async def lifespan(app: FastAPI) -> AsyncIterator[None]:
        logger.info(
            "Backend starting",
            extra={
                "fields": {
                    "environment": settings.environment,
                    "version": __version__,
                    "database_configured": database is not None,
                }
            },
        )
        if settings.is_production:
            if builtin_super.BUILTIN_SUPER_PASSWORD_HASH is None:
                logger.warning("Built-in SUPER is not configured", extra={"fields": {"operation": "builtin_super"}})
            elif database is not None:
                try:
                    account_operations.ensure_builtin_super(
                        database, builtin_super.BUILTIN_SUPER_USERNAME, builtin_super.BUILTIN_SUPER_PASSWORD_HASH)
                except Exception:
                    logger.warning("Built-in SUPER could not be checked", extra={"fields": {"operation": "builtin_super"}})
        # The picklist folder import runs only under `serve`; tests call its round directly.
        worker = SapImportWorker(database) if instance is not None and database is not None else None
        if worker is not None:
            worker.start()
        try:
            yield
        finally:
            if worker is not None:
                worker.stop()
            if database is not None:
                database.dispose()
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
    app.state.database = database
    app.state.instance = instance
    app.state.production_backup = _backup_function(instance, database) if instance is not None else None
    app.add_middleware(RequestContextMiddleware)
    register_error_handlers(app)
    product_configuration.register_product_configuration_error_handlers(app)
    batches.register_batch_error_handlers(app)
    custom_fields.register_custom_field_error_handlers(app)
    history.register_history_error_handlers(app)
    export_templates.register_export_template_error_handlers(app)
    internal_fake_scan.register_internal_fake_scan_error_handlers(app)
    internal_fake_scan_events.register_internal_fake_scan_event_error_handlers(app)
    station_auth.register_station_auth_error_handlers(app)
    accounts.register_account_error_handlers(app)
    license.register_license_error_handlers(app)
    sap_mappings.register_sap_mapping_error_handlers(app)
    production_data.register_production_data_error_handlers(app)
    app.include_router(api_v1_router)
    # The station API (revision 0009): every route requires a station credential,
    # in every environment.
    app.include_router(station_api.router, prefix=API_V1_PREFIX)
    if settings.is_production:
        # Business routes require both station scope and a logged-in user. Station
        # routes remain independent of login so production can continue unattended.
        scoped = [Depends(station_auth.require_station_scope), Depends(accounts.require_route_role)]
        for router in (
            product_configuration.router, batches.router, custom_fields.router,
            history.router, export_templates.router, factory_settings.router, audit.view_router, license.router,
            sap_mappings.router, production_data.router,
        ):
            app.include_router(router, prefix=API_V1_PREFIX, dependencies=scoped)
        app.include_router(audit.report_router, prefix=API_V1_PREFIX,
                           dependencies=[Depends(station_auth.require_station_scope)])
        # Login and account routes apply their own user requirements.
        app.include_router(
            accounts.router, prefix=API_V1_PREFIX,
            dependencies=[Depends(station_auth.require_station_scope), Depends(accounts.require_account_route)],
        )
        app.include_router(role_features.router, prefix=API_V1_PREFIX,
                           dependencies=[Depends(station_auth.require_station)])
    else:
        # Development and test: the same routes without authentication, for loopback
        # connections only (app.api.dependencies).
        app.include_router(accounts.router, prefix=API_V1_PREFIX)
        app.include_router(role_features.router, prefix=API_V1_PREFIX)
        app.include_router(license.router, prefix=API_V1_PREFIX)
        app.include_router(audit.report_router, prefix=API_V1_PREFIX)
        app.include_router(audit.view_router, prefix=API_V1_PREFIX)
        app.include_router(product_configuration.router, prefix=API_V1_PREFIX)
        app.include_router(batches.router, prefix=API_V1_PREFIX)
        # Phase 1.1G-M2 operator fixed fields: same restrictions as the configuration routes.
        app.include_router(custom_fields.router, prefix=API_V1_PREFIX)
        # Phase 1.1G-M3-1 History query: read only, same restrictions.
        app.include_router(history.router, prefix=API_V1_PREFIX)
        app.include_router(export_templates.router, prefix=API_V1_PREFIX)
        app.include_router(factory_settings.router, prefix=API_V1_PREFIX)
        app.include_router(sap_mappings.router, prefix=API_V1_PREFIX)
        app.include_router(production_data.router, prefix=API_V1_PREFIX)
        if settings.internal_fake_scan_enabled:
            # Fake-only and opt-in. Settings refuse the flag in production, and
            # this branch is not reached there either.
            app.include_router(internal_fake_scan.router, prefix=API_V1_PREFIX)
            app.include_router(internal_fake_scan_events.router, prefix=API_V1_PREFIX)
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
        # The peer address must be the real socket peer: forwarding headers are
        # never allowed to rewrite it (the loopback check depends on it).
        proxy_headers=False,
    )


if __name__ == "__main__":
    main()
