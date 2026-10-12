"""Database infrastructure without a PostgreSQL server.

Two kinds of test live here, and neither proves behaviour against a real server:

- lifecycle tests replace the session with a recording stand-in, to check the
  order of commit / rollback / close;
- connection-failure tests make a genuine connection attempt to a loopback port
  nothing listens on.

Behaviour against a real PostgreSQL is covered by test_database_integration.py.
"""

import json
from collections.abc import Callable

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient
from sqlalchemy import text
from sqlalchemy.exc import IntegrityError, InterfaceError, OperationalError

from app.infrastructure.database import (
    DRIVER_NAME,
    Database,
    DatabaseCommitOutcomeUnknownError,
    DatabaseError,
    DatabaseTransactionError,
    DatabaseUnavailableError,
    is_connection_failure,
    is_definite_commit_failure,
)
from tests.database_support import DB_PASSWORD, full_exception_text, unreachable_database_url


class _DriverError(Exception):
    """Stands in for a psycopg error; `sqlstate` is None when the server never answered."""

    def __init__(self, sqlstate: str | None) -> None:
        super().__init__(f"synthetic driver failure, password={DB_PASSWORD}")
        self.sqlstate = sqlstate


def _operational_error(sqlstate: str | None, invalidated: bool = False) -> OperationalError:
    return OperationalError(
        "SELECT 1", {}, _DriverError(sqlstate), connection_invalidated=invalidated
    )


class _RecordingSession:
    def __init__(
        self,
        commit_error: Exception | None = None,
        rollback_error: Exception | None = None,
        flush_error: Exception | None = None,
        invalidate_error: Exception | None = None,
    ) -> None:
        self.calls: list[str] = []
        self._commit_error = commit_error
        self._rollback_error = rollback_error
        self._flush_error = flush_error
        self._invalidate_error = invalidate_error

    def flush(self) -> None:
        self.calls.append("flush")
        if self._flush_error is not None:
            raise self._flush_error

    def invalidate(self) -> None:
        self.calls.append("invalidate")
        if self._invalidate_error is not None:
            raise self._invalidate_error

    def commit(self) -> None:
        self.calls.append("commit")
        if self._commit_error is not None:
            raise self._commit_error

    def rollback(self) -> None:
        self.calls.append("rollback")
        if self._rollback_error is not None:
            raise self._rollback_error

    def close(self) -> None:
        self.calls.append("close")


@pytest.fixture
def database() -> Database:
    # Never connected in the lifecycle tests: building a Database opens nothing.
    return Database(unreachable_database_url())


def _with_session(database: Database, session: _RecordingSession) -> Database:
    database._session_factory = lambda: session  # type: ignore[assignment,return-value]
    return database


# --- engine ---------------------------------------------------------------


def test_creating_a_database_opens_no_connection(database: Database) -> None:
    assert database.engine.pool.checkedout() == 0
    assert database.engine.url.drivername == DRIVER_NAME


def test_engine_hides_parameters_and_never_echoes(database: Database) -> None:
    assert database.engine.hide_parameters is True
    assert not database.engine.echo


def test_engine_description_masks_the_password(database: Database) -> None:
    assert DB_PASSWORD not in repr(database.engine)
    assert DB_PASSWORD not in str(database.engine.url)


# --- session lifecycle (recording stand-in) -------------------------------


def test_session_is_closed_and_never_committed_implicitly(database: Database) -> None:
    session = _RecordingSession()

    with _with_session(database, session).session():
        pass

    assert session.calls == ["close"]


def test_session_is_closed_when_the_block_raises(database: Database) -> None:
    session = _RecordingSession()

    with pytest.raises(KeyError):
        with _with_session(database, session).session():
            raise KeyError("synthetic")

    assert session.calls == ["close"]


def test_transaction_flushes_commits_once_then_closes(database: Database) -> None:
    session = _RecordingSession()

    with _with_session(database, session).transaction():
        assert session.calls == []

    assert session.calls == ["flush", "commit", "close"]


def test_transaction_rolls_back_and_reraises_the_callers_exception(database: Database) -> None:
    session = _RecordingSession()
    raised = KeyError("synthetic")

    with pytest.raises(KeyError) as excinfo:
        with _with_session(database, session).transaction():
            raise raised

    assert excinfo.value is raised
    assert session.calls == ["rollback", "close"]


def test_statement_error_inside_the_block_is_not_disguised(database: Database) -> None:
    # A constraint violation is the caller's to handle; it is not "unavailable".
    session = _RecordingSession()
    raised = IntegrityError("INSERT", {}, _DriverError("23505"))

    with pytest.raises(IntegrityError) as excinfo:
        with _with_session(database, session).transaction():
            raise raised

    assert excinfo.value is raised
    assert session.calls == ["rollback", "close"]


# --- COMMIT: known failure versus unknown outcome -------------------------


def _leave_block(database: Database, session: _RecordingSession) -> bool:
    """Runs an empty transaction; returns only if the block exited normally."""
    with _with_session(database, session).transaction():
        pass
    return True


@pytest.mark.parametrize("sqlstate", ["23505", "23503", "40001", "40P01"])
def test_commit_rejected_by_the_server_is_a_known_failure(
    database: Database, sqlstate: str
) -> None:
    # Deferred constraint, serialization failure, deadlock: the server answered.
    session = _RecordingSession(commit_error=IntegrityError("COMMIT", {}, _DriverError(sqlstate)))

    with pytest.raises(DatabaseTransactionError) as excinfo:
        _leave_block(database, session)

    assert session.calls == ["flush", "commit", "rollback", "close"]
    assert DB_PASSWORD not in str(excinfo.value)
    assert isinstance(excinfo.value.__cause__, IntegrityError)


@pytest.mark.parametrize(
    "commit_error",
    [
        _operational_error(None),  # socket dropped, no reply
        _operational_error("08006"),  # connection failure
        _operational_error("08007"),  # transaction resolution unknown
        _operational_error("57P01"),  # server shut down
        _operational_error("40001", invalidated=True),
        InterfaceError("COMMIT", {}, _DriverError(None)),
        TimeoutError("synthetic"),
        RuntimeError("synthetic"),
    ],
    ids=[
        "no-reply",
        "08006",
        "08007",
        "57P01",
        "invalidated",
        "interface-error",
        "timeout",
        "unexpected-exception",
    ],
)
def test_unconfirmed_commit_is_reported_as_unknown_never_as_not_saved(
    database: Database, commit_error: Exception
) -> None:
    session = _RecordingSession(commit_error=commit_error)

    with pytest.raises(DatabaseCommitOutcomeUnknownError) as excinfo:
        _leave_block(database, session)

    # The connection is discarded, not rolled back and reused.
    assert session.calls == ["flush", "commit", "invalidate", "close"]
    assert excinfo.value.__cause__ is commit_error
    assert "may or may not" in str(excinfo.value)
    assert DB_PASSWORD not in str(excinfo.value)


def test_unknown_outcome_cannot_be_caught_as_a_known_failure() -> None:
    # A handler for "not saved" or "unavailable" must never swallow "unknown".
    assert not issubclass(DatabaseCommitOutcomeUnknownError, DatabaseTransactionError)
    assert not issubclass(DatabaseCommitOutcomeUnknownError, DatabaseUnavailableError)
    assert not issubclass(DatabaseTransactionError, DatabaseCommitOutcomeUnknownError)
    assert not issubclass(DatabaseUnavailableError, DatabaseCommitOutcomeUnknownError)
    assert issubclass(DatabaseCommitOutcomeUnknownError, DatabaseError)


def test_failed_flush_is_a_known_failure_and_commit_is_never_sent(database: Database) -> None:
    session = _RecordingSession(flush_error=IntegrityError("INSERT", {}, _DriverError("23505")))

    with pytest.raises(DatabaseTransactionError):
        _leave_block(database, session)

    assert session.calls == ["flush", "rollback", "close"]


def test_connection_lost_before_commit_is_unavailable_not_unknown(database: Database) -> None:
    # COMMIT was never issued, so the outcome is known: nothing was saved.
    session = _RecordingSession(flush_error=_operational_error(None))

    with pytest.raises(DatabaseUnavailableError):
        _leave_block(database, session)

    assert session.calls == ["flush", "rollback", "close"]


def test_failing_invalidate_does_not_hide_the_unknown_outcome(database: Database) -> None:
    session = _RecordingSession(
        commit_error=_operational_error(None), invalidate_error=RuntimeError("synthetic")
    )

    with pytest.raises(DatabaseCommitOutcomeUnknownError):
        _leave_block(database, session)

    assert session.calls == ["flush", "commit", "invalidate", "close"]


@pytest.mark.parametrize("sqlstate", ["23505", "40001", "40P01", "55P03"])
def test_statement_level_sqlstate_is_a_definite_commit_failure(sqlstate: str) -> None:
    assert is_definite_commit_failure(_operational_error(sqlstate))
    assert is_definite_commit_failure(IntegrityError("COMMIT", {}, _DriverError(sqlstate)))


@pytest.mark.parametrize("sqlstate", [None, "08006", "08007", "28P01", "57P01", "57P03"])
def test_connection_level_error_is_never_a_definite_commit_failure(sqlstate: str | None) -> None:
    assert not is_definite_commit_failure(_operational_error(sqlstate))


def test_non_database_exception_is_never_a_definite_commit_failure() -> None:
    assert not is_definite_commit_failure(RuntimeError("synthetic"))
    assert not is_definite_commit_failure(_operational_error("40001", invalidated=True))


def test_connection_lost_inside_the_block_is_reported_as_unavailable(database: Database) -> None:
    session = _RecordingSession()

    with pytest.raises(DatabaseUnavailableError) as excinfo:
        with _with_session(database, session).transaction():
            raise _operational_error("08006")

    assert session.calls == ["rollback", "close"]
    assert DB_PASSWORD not in str(excinfo.value)


def test_failing_rollback_does_not_hide_the_original_error(database: Database) -> None:
    session = _RecordingSession(rollback_error=_operational_error(None))
    raised = KeyError("synthetic")

    with pytest.raises(KeyError) as excinfo:
        with _with_session(database, session).transaction():
            raise raised

    assert excinfo.value is raised
    assert session.calls == ["rollback", "close"]


# --- classification -------------------------------------------------------


@pytest.mark.parametrize("sqlstate", [None, "08000", "08006", "28P01", "3D000", "53300", "57P03"])
def test_connection_class_errors_are_connection_failures(sqlstate: str | None) -> None:
    assert is_connection_failure(_operational_error(sqlstate))
    assert is_connection_failure(InterfaceError("SELECT 1", {}, _DriverError(sqlstate)))


@pytest.mark.parametrize("sqlstate", ["40001", "40P01", "55P03", "57014"])
def test_statement_level_errors_are_not_connection_failures(sqlstate: str) -> None:
    # Serialization failure, deadlock, lock not available, query cancelled.
    assert not is_connection_failure(_operational_error(sqlstate))


def test_invalidated_connection_is_a_connection_failure() -> None:
    assert is_connection_failure(_operational_error("57014", invalidated=True))


def test_other_exceptions_are_not_connection_failures() -> None:
    assert not is_connection_failure(IntegrityError("INSERT", {}, _DriverError(None)))
    assert not is_connection_failure(RuntimeError("synthetic"))


# --- genuine connection failures (nothing listens on the port) ------------


def test_check_connection_fails_clearly_when_postgresql_is_unreachable(database: Database) -> None:
    with pytest.raises(DatabaseUnavailableError) as excinfo:
        database.check_connection()

    assert str(excinfo.value) == "The database is unavailable."
    # The driver's own text sits in the cause chain; it must not carry the password.
    assert DB_PASSWORD not in full_exception_text(excinfo.value)
    assert database.engine.pool.checkedout() == 0


def test_transaction_fails_clearly_when_postgresql_is_unreachable(database: Database) -> None:
    reached_after_block = False

    with pytest.raises(DatabaseUnavailableError) as excinfo:
        with database.transaction() as session:
            session.execute(text("SELECT 1"))
        reached_after_block = True

    assert not reached_after_block
    assert DB_PASSWORD not in full_exception_text(excinfo.value)
    assert database.engine.pool.checkedout() == 0


def test_dispose_can_be_called_on_an_unused_database(database: Database) -> None:
    database.dispose()

    assert database.engine.pool.checkedout() == 0


# --- application ownership and the readiness endpoint ---------------------


def test_application_without_a_database_url_owns_no_database(app: FastAPI) -> None:
    assert app.state.database is None


def test_application_disposes_its_database_at_shutdown(
    make_app: Callable[..., FastAPI], monkeypatch: pytest.MonkeyPatch
) -> None:
    disposed: list[Database] = []
    monkeypatch.setattr(Database, "dispose", lambda self: disposed.append(self))
    app = make_app(database_url=unreachable_database_url())

    with TestClient(app) as client:
        assert disposed == []
        # Liveness does not depend on the database.
        assert client.get("/api/v1/health").status_code == 200

    assert disposed == [app.state.database]


def test_readiness_is_503_when_the_database_is_not_configured(
    client: TestClient, capsys: pytest.CaptureFixture[str]
) -> None:
    response = client.get("/api/v1/health/ready")

    assert response.status_code == 503
    assert response.json() == {
        "error_code": "service_unavailable",
        "message": "The database is not available.",
        "correlation_id": response.headers["X-Correlation-ID"],
    }
    errors = [
        record
        for record in map(json.loads, capsys.readouterr().err.splitlines())
        if record["level"] == "ERROR"
    ]
    assert errors[0]["exception_type"] == "DatabaseNotConfiguredError"
    assert client.get("/api/v1/health").status_code == 200


@pytest.mark.parametrize(
    "settings",
    [
        {"environment": "development"},
        {"environment": "test"},
        {"environment": "production", "installation_id": "synthetic-install-01"},
    ],
    ids=lambda s: s["environment"],
)
def test_readiness_is_503_and_leaks_nothing_when_postgresql_is_unreachable(
    make_app: Callable[..., FastAPI],
    capsys: pytest.CaptureFixture[str],
    settings: dict[str, str],
) -> None:
    url = unreachable_database_url()

    with TestClient(make_app(database_url=url, **settings)) as client:
        response = client.get("/api/v1/health/ready")
        liveness = client.get("/api/v1/health")

    assert response.status_code == 503
    assert response.json()["message"] == "The database is not available."
    assert liveness.status_code == 200

    captured = capsys.readouterr()
    for forbidden in (DB_PASSWORD, "synthetic_user", url, "127.0.0.1"):
        assert forbidden not in response.text
    assert DB_PASSWORD not in captured.err + captured.out
    assert "Traceback" not in captured.err + captured.out

    records = [json.loads(line) for line in captured.err.splitlines() if line]
    error = next(record for record in records if record["level"] == "ERROR")
    assert error["exception_type"] == "DatabaseUnavailableError"
    assert error["caused_by"][0] == "OperationalError"
    assert error["error_code"] == "service_unavailable"
