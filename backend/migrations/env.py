"""Alembic environment.

Migrations are run explicitly by a person or a deployment step; the application
never runs them at startup. The database URL comes from the backend settings
(SMARTTRACK_DATABASE_URL), never from alembic.ini.

A caller that already holds validated settings (tests, tooling) can pass them as
`config.attributes["settings"]` instead of having them loaded from the
environment.

Failures are reported as Alembic's CommandError with fixed text, so the command
line prints one `FAILED:` line instead of a traceback. The driver's own message
(which names the host, port, user and can quote row data) is never printed; the
log records the exception types only.
"""

import logging

from alembic import context
from alembic.util import CommandError
from sqlalchemy.exc import SQLAlchemyError

from app.config import ConfigurationError, Settings, load_settings
from app.infrastructure.database import Database, DatabaseError, DatabaseNotConfiguredError
from app.infrastructure.logging_setup import configure_logging
from app.infrastructure import models  # noqa: F401  (registers the tables on Base.metadata)
from app.infrastructure.orm_base import Base

config = context.config
target_metadata = Base.metadata
logger = logging.getLogger("smarttrack.migrations")


def run_migrations_offline() -> None:
    """Writes the migration SQL to the output without connecting to anything."""
    context.configure(
        dialect_name="postgresql",
        target_metadata=target_metadata,
        literal_binds=True,
        dialect_opts={"paramstyle": "named"},
    )
    with context.begin_transaction():
        context.run_migrations()


def _load_settings() -> Settings:
    supplied = config.attributes.get("settings")
    if supplied is not None:
        return supplied
    try:
        return load_settings()
    except ConfigurationError as exc:
        # Already fixed text that names settings, never their values.
        raise CommandError(str(exc)) from None


def run_migrations_online() -> None:
    settings = _load_settings()
    if not logging.getLogger().handlers:
        # Command-line use: the same structured, exception-text-free log as the backend.
        configure_logging(settings.log_level, include_stack=not settings.is_production)

    try:
        if settings.database_url is None:
            raise DatabaseNotConfiguredError()
        database = Database(settings.database_url)
    except DatabaseError as exc:
        raise CommandError(str(exc)) from None

    try:
        database.check_connection()
        with database.engine.connect() as connection:
            context.configure(connection=connection, target_metadata=target_metadata)
            with context.begin_transaction():
                context.run_migrations()
    except DatabaseError as exc:
        logger.error("Migration could not start", exc_info=exc)
        raise CommandError(str(exc)) from None
    except SQLAlchemyError as exc:
        logger.error("Migration failed", exc_info=exc)
        sqlstate = getattr(getattr(exc, "orig", None), "sqlstate", None)
        if sqlstate == "P0010":
            raise CommandError("Cannot downgrade 0010: fixed field names do not satisfy the 0009 ASCII rule.") from None
        raise CommandError(
            f"The migration failed with a database error ({type(exc).__name__},"
            f" SQLSTATE {sqlstate or 'none'}). Whether it was applied must be checked with"
            " `alembic current` before running it again."
        ) from None
    finally:
        database.dispose()


if context.is_offline_mode():
    run_migrations_offline()
else:
    run_migrations_online()
