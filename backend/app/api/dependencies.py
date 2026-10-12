"""Request-scoped access to resources the application owns."""

from fastapi import Request

from app.infrastructure.database import Database, DatabaseNotConfiguredError


def get_database(request: Request) -> Database:
    database: Database | None = request.app.state.database
    if database is None:
        raise DatabaseNotConfiguredError()
    return database
