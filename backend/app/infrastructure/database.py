"""PostgreSQL access: engine ownership, session lifecycle, transaction boundaries.

One `Database` object owns one SQLAlchemy engine and its connection pool. The
application creates it once (see `app.main`), and disposes it at shutdown.
Nothing here creates, drops or migrates a schema; migrations are run explicitly
with Alembic (see `backend/migrations`).

Error messages raised from this module are fixed text. They never contain the
connection URL, the password, a SQL statement or a bound parameter value.

What a caller knows after `Database.transaction()`:

- the block exits normally: the COMMIT was acknowledged; the work is durable;
- DatabaseCommitOutcomeUnknownError: COMMIT was sent, or may have been, and no
  definite answer came back. The work may or may not have been saved;
- any other exception: no COMMIT was acknowledged and nothing was saved.

An unknown outcome is never reported as "not saved" and is never retried here.
Future workflows that record scans must therefore carry a stable event ID in
what they write, and after an unknown outcome must reconcile against the
database (look the event ID up in a new transaction) before deciding whether to
retry. Retrying blindly can record the same event twice; assuming failure can
lose the fact that it was recorded.
"""

from collections.abc import Callable, Iterator
from contextlib import contextmanager

from pydantic import SecretStr
from sqlalchemy import URL, create_engine, text
from sqlalchemy.engine import Engine, make_url
from sqlalchemy.exc import (
    ArgumentError,
    DBAPIError,
    InterfaceError,
    OperationalError,
    SQLAlchemyError,
)
from sqlalchemy.orm import Session, sessionmaker

# psycopg 3 is the only supported driver. A bare `postgresql://` URL is accepted
# and bound to it explicitly, because SQLAlchemy would otherwise pick psycopg2.
DRIVER_NAME = "postgresql+psycopg"
_ACCEPTED_DRIVER_NAMES = frozenset({"postgresql", DRIVER_NAME})

APPLICATION_NAME = "smart-track-backend"
CONNECT_TIMEOUT_SECONDS = 5
POOL_SIZE = 5
POOL_MAX_OVERFLOW = 5
POOL_TIMEOUT_SECONDS = 10

# SQLSTATE values that mean "no usable connection" rather than "this statement
# failed": class 08 (connection exception), class 28 (authorization), unknown
# database, too many connections, and the server shutting down or starting up.
_CONNECTION_SQLSTATE_CLASSES = ("08", "28")
_CONNECTION_SQLSTATES = frozenset({"3D000", "53300", "57P01", "57P02", "57P03"})


class DatabaseError(Exception):
    """Base class. Messages are fixed text and safe to log or display."""


class DatabaseNotConfiguredError(DatabaseError):
    def __init__(self) -> None:
        super().__init__("The database is not configured (SMARTTRACK_DATABASE_URL is not set).")


class DatabaseUnavailableError(DatabaseError):
    def __init__(self) -> None:
        super().__init__("The database is unavailable.")


class DatabaseTransactionError(DatabaseError):
    """The database rejected the transaction. Known outcome: nothing was saved."""

    def __init__(self) -> None:
        super().__init__("The database transaction failed and was rolled back.")


class DatabaseCommitOutcomeUnknownError(DatabaseError):
    """COMMIT was attempted and its result could not be confirmed.

    The transaction may have been saved or not. Deliberately not a subclass of
    DatabaseUnavailableError or DatabaseTransactionError, so a handler written
    for a known failure cannot catch it by accident. Do not retry without first
    checking the database for the work (by its stable event ID).
    """

    def __init__(self) -> None:
        super().__init__(
            "The outcome of the database commit is unknown: the transaction may or may not"
            " have been saved."
        )


def parse_database_url(value: SecretStr | str) -> URL:
    """Validates a PostgreSQL URL and binds it to the psycopg 3 driver.

    Raises ValueError with a fixed message; the rejected value is never included.
    """
    raw = value.get_secret_value() if isinstance(value, SecretStr) else value
    try:
        url = make_url(raw)
    except (ArgumentError, ValueError):
        # ValueError: SQLAlchemy lets a non-numeric port through to int().
        raise ValueError("database_url is not a valid database URL") from None
    if url.drivername not in _ACCEPTED_DRIVER_NAMES:
        raise ValueError(
            "database_url must be a PostgreSQL URL (postgresql:// or postgresql+psycopg://)"
        )
    if not url.host:
        raise ValueError("database_url must name a host")
    if not url.database:
        raise ValueError("database_url must name a database")
    if url.port is not None and not 1 <= url.port <= 65535:
        raise ValueError("database_url port must be between 1 and 65535")
    return url.set(drivername=DRIVER_NAME)


def is_connection_failure(exc: BaseException) -> bool:
    """True when the error means the database cannot be reached or used at all."""
    if not isinstance(exc, (OperationalError, InterfaceError)):
        return False
    if exc.connection_invalidated:
        return True
    sqlstate = getattr(exc.orig, "sqlstate", None)
    if sqlstate is None:
        # No server reply at all: refused, timed out, DNS failure, dropped socket.
        return True
    return sqlstate.startswith(_CONNECTION_SQLSTATE_CLASSES) or sqlstate in _CONNECTION_SQLSTATES


def is_definite_commit_failure(exc: BaseException) -> bool:
    """True only when the server itself answered COMMIT with a statement-level error.

    That is the one case in which a failed COMMIT is known not to have saved
    anything (a deferred constraint, a serialization failure). A dropped
    connection, a timeout, a server shutdown or any error without a SQLSTATE
    proves nothing either way.
    """
    if not isinstance(exc, DBAPIError) or exc.connection_invalidated:
        return False
    if getattr(exc.orig, "sqlstate", None) is None:
        return False
    return not is_connection_failure(exc)


class Database:
    """Owns the engine and hands out sessions. Create one per application."""

    def __init__(self, url: SecretStr | str) -> None:
        # Creating the engine opens no connection; the first use does.
        self._engine: Engine = create_engine(
            parse_database_url(url),
            pool_pre_ping=True,
            pool_size=POOL_SIZE,
            max_overflow=POOL_MAX_OVERFLOW,
            pool_timeout=POOL_TIMEOUT_SECONDS,
            # Keeps bound values (later: barcodes) out of SQLAlchemy error text.
            hide_parameters=True,
            connect_args={
                "connect_timeout": CONNECT_TIMEOUT_SECONDS,
                "application_name": APPLICATION_NAME,
            },
        )
        self._session_factory: Callable[[], Session] = sessionmaker(
            bind=self._engine, expire_on_commit=False
        )

    @property
    def engine(self) -> Engine:
        return self._engine

    @contextmanager
    def session(self) -> Iterator[Session]:
        """A session that is always closed on exit and never commits by itself.

        Meant for reading. Whatever was not committed is rolled back when the
        session closes. Do not call `commit()` on it: work that must be saved
        goes through `transaction()`, which is the only place the commit outcome
        (saved, not saved, unknown) is classified.
        """
        session = self._session_factory()
        try:
            yield session
        except (OperationalError, InterfaceError) as exc:
            if is_connection_failure(exc):
                raise DatabaseUnavailableError() from exc
            raise
        finally:
            # Returns the connection to the pool; rolls back anything uncommitted.
            session.close()

    @contextmanager
    def transaction(self) -> Iterator[Session]:
        """One unit of work: committed if the block completes, rolled back otherwise.

        Outcomes, as seen by the caller:

        - normal exit: COMMIT was acknowledged. The work is durable.
        - an exception raised inside the block: rolled back, nothing saved. The
          exception is re-raised unchanged, except that a lost connection becomes
          DatabaseUnavailableError. No COMMIT was sent.
        - DatabaseTransactionError: pending changes could not be flushed, or the
          server answered COMMIT with an error. Nothing saved.
        - DatabaseUnavailableError: the connection was lost before COMMIT was
          sent. Nothing saved.
        - DatabaseCommitOutcomeUnknownError: COMMIT was sent and no definite
          answer came back. The work may or may not be saved; see the module
          docstring for what a caller must do.

        Callers must not act on the result (for example dispatch a device
        request) from inside the block: only after it has exited normally.
        """
        with self.session() as session:
            try:
                yield session
            except BaseException:
                _rollback_quietly(session)
                raise

            # Pending ORM changes are sent before COMMIT, so that a failure here
            # is still a known failure: COMMIT has not been issued yet.
            try:
                session.flush()
            except SQLAlchemyError as exc:
                _rollback_quietly(session)
                if is_connection_failure(exc):
                    raise DatabaseUnavailableError() from exc
                raise DatabaseTransactionError() from exc

            try:
                session.commit()
            except Exception as exc:
                if is_definite_commit_failure(exc):
                    _rollback_quietly(session)
                    raise DatabaseTransactionError() from exc
                # The connection can no longer be trusted; it is discarded, not
                # returned to the pool.
                _invalidate_quietly(session)
                raise DatabaseCommitOutcomeUnknownError() from exc

    def check_connection(self) -> None:
        """Runs `SELECT 1`. Raises DatabaseUnavailableError if that is not possible."""
        try:
            with self._engine.connect() as connection:
                connection.execute(text("SELECT 1"))
        except SQLAlchemyError as exc:
            raise DatabaseUnavailableError() from exc

    def dispose(self) -> None:
        """Closes every pooled connection. Called once, at application shutdown."""
        self._engine.dispose()


def _rollback_quietly(session: Session) -> None:
    # A rollback on a dead connection fails too. The original error is the one
    # worth reporting, and closing the session discards the connection anyway.
    try:
        session.rollback()
    except SQLAlchemyError:
        pass


def _invalidate_quietly(session: Session) -> None:
    try:
        session.invalidate()
    except Exception:
        pass
