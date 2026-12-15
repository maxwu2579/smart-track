"""The Fake scanning slice against the real PostgreSQL test database (Phase 1.1E, Gate A).

Skipped unless STV2_TEST_DATABASE_URL is set. The database is reached only
through the guarded fixtures in tests/conftest.py, which refuse anything but the
dedicated local test database, apply every migration once for this module, empty
the application tables after each test and remove the schema at the end.
Synthetic data only. No device is involved: the backend never calls one.
"""

import threading
import time
import uuid
from collections.abc import Callable, Iterator
from concurrent.futures import ThreadPoolExecutor
from datetime import UTC, datetime, timedelta, timezone
from decimal import Decimal

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient
from sqlalchemy import text
from sqlalchemy.exc import IntegrityError
from sqlalchemy.orm import Session

from app.application import batches, history_setting, reject_dispatch, scan_events
from app.application import product_configuration as configuration
from app.application import scan_observations as observations
from app.domain.scan_event import RedReason, RejectState, ScanEvent, ScanResult
from app.domain.scan_observation import BarcodeClaim, ScanObservation
from app.infrastructure.database import (
    Database,
    DatabaseCommitOutcomeUnknownError,
    DatabaseTransactionError,
    DatabaseUnavailableError,
)
from tests.conftest import loopback_client
from tests.database_support import TEST_DATABASE_URL

pytestmark = pytest.mark.skipif(
    not TEST_DATABASE_URL,
    reason="PostgreSQL integration not verified: STV2_TEST_DATABASE_URL is not set",
)

PASS, RED, NO_READ = ScanResult.PASS, ScanResult.RED, ScanResult.NO_READ
DUP, LOW, SHORT = RedReason.DUPLICATE, RedReason.LOW_SCORE, RedReason.COUNT_TOO_SHORT
CAPTURED = datetime(2026, 1, 2, 3, 4, 5, 123456, tzinfo=UTC)
FAKE = "/api/v1/internal/fake"
EVENTS = f"{FAKE}/scan-events"
NEW_TABLES = ("scan_decisions", "reject_requests", "scan_history", "history_setting_changes")
ALL_STORES = ("global_barcodes", "event_receipts", "scan_decisions", "reject_requests", "scan_history")


@pytest.fixture
def database(clean_database: Database) -> Database:
    return clean_database


class Context:
    """One Factory with a Product (minimum Score 50, Expected Count 12) and a Batch."""

    def __init__(self, database: Database, code: str = "1") -> None:
        self.database = database
        self.factory_id = configuration.create_factory(
            database, code=f"F{code}", name=f"Synthetic factory {code}"
        ).id
        self.product_id = self.product(f"P{code}")
        self.batch_id = self.batch(f"B{code}")

    def product(self, code: str, *, score: str = "50", count: int = 12) -> uuid.UUID:
        product_id = configuration.create_product(
            self.database, factory_id=self.factory_id, code=code, name=f"Synthetic product {code}"
        ).id
        _profile(self.database, product_id, score, count)
        return product_id

    def batch(self, code: str) -> uuid.UUID:
        return batches.create_batch(self.database, factory_id=self.factory_id, code=code).id


def _profile(database: Database, product_id: uuid.UUID, score: str, count: int) -> uuid.UUID:
    return configuration.create_barcode_profile_version(
        database,
        product_id=product_id,
        min_camera_score=Decimal(score),
        expected_camera_count=count,
        barcode_format={},
    ).id


_UNSET = object()


def _event(
    context: Context,
    barcode: str,
    *,
    event: uuid.UUID | None = None,
    product_id: uuid.UUID | None = None,
    batch_id: object = _UNSET,
    score: str = "90",
    count: int = 12,
    captured_at: datetime = CAPTURED,
) -> ScanEvent:
    return ScanEvent.create(
        source_event_id=event or uuid.uuid4(),
        product_id=product_id or context.product_id,
        batch_id=context.batch_id if batch_id is _UNSET else batch_id,
        barcode=barcode,
        camera_score=Decimal(score),
        camera_count=count,
        captured_at=captured_at,
    )


def _scan(context: Context, barcode: str, **kwargs: object) -> scan_events.ProcessedScan:
    return scan_events.process_scan_event(
        context.database,
        _event(context, barcode, **kwargs),  # type: ignore[arg-type]
    )


def _count(database: Database, table: str) -> int:
    with database.session() as session:
        return session.execute(text(f"SELECT count(*) FROM {table}")).scalar_one()


def _counts(database: Database) -> dict[str, int]:
    return {table: _count(database, table) for table in ALL_STORES}


def _rows(database: Database, table: str, order: str) -> list[tuple[object, ...]]:
    with database.session() as session:
        return [tuple(r) for r in session.execute(text(f"SELECT * FROM {table} ORDER BY {order}"))]


def _snapshot(database: Database) -> dict[str, list[tuple[object, ...]]]:
    """Every column of every row of every store of the slice."""
    snapshot = {
        table: _rows(database, table, "source_event_id")
        for table in ALL_STORES
        if table != "global_barcodes"
    }
    snapshot["global_barcodes"] = _rows(database, "global_barcodes", 'barcode COLLATE "C"')
    return snapshot


def _history(database: Database) -> list[dict[str, object]]:
    with database.session() as session:
        return [
            dict(row)
            for row in session.execute(
                text(
                    "SELECT source_event_id, barcode, camera_score, camera_count, captured_at"
                    " FROM scan_history ORDER BY created_at, source_event_id"
                )
            ).mappings()
        ]


def _wait_until_blocked(database: Database) -> None:
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline:
        with database.session() as session:
            waiting = session.execute(
                text(
                    "SELECT count(*) FROM pg_stat_activity"
                    " WHERE datname = current_database() AND wait_event_type = 'Lock'"
                )
            ).scalar_one()
        if waiting:
            return
        time.sleep(0.02)
    pytest.fail("no session started waiting on a lock")


# --- the schema as PostgreSQL holds it ---------------------------------------


def test_new_tables_have_exactly_the_reviewed_constraints_and_no_index(
    database: Database,
) -> None:
    tables = ", ".join(f"'{table}'::regclass" for table in NEW_TABLES)
    with database.session() as session:
        constraints = {
            (row.table, row.conname, row.contype)
            for row in session.execute(
                text(
                    'SELECT conrelid::regclass::text AS "table", conname, contype::text'
                    f" FROM pg_constraint WHERE conrelid IN ({tables})"
                    # PostgreSQL 18 also lists NOT NULL here; those are per column.
                    " AND contype::text <> 'n'"
                )
            )
        }
        indexes = set(
            session.execute(
                text(
                    "SELECT indexname FROM pg_indexes WHERE schemaname = current_schema()"
                    " AND tablename = ANY(:tables)"
                ),
                {"tables": list(NEW_TABLES)},
            ).scalars()
        )
        collations = dict(
            session.execute(
                text(
                    "SELECT table_name, collation_name FROM information_schema.columns"
                    " WHERE table_schema = current_schema() AND column_name = 'barcode'"
                    " AND table_name IN ('reject_requests', 'scan_history')"
                )
            ).all()
        )
        triggers = session.execute(
            text(f"SELECT count(*) FROM pg_trigger WHERE NOT tgisinternal AND tgrelid IN ({tables})")
        ).scalar_one()

    assert constraints == {
        ("scan_decisions", "pk_scan_decisions", "p"),
        ("scan_decisions", "fk_scan_decisions_source_event_id_event_receipts", "f"),
        ("scan_decisions", "ck_scan_decisions_result_known", "c"),
        ("scan_decisions", "ck_scan_decisions_red_iff_reason", "c"),
        ("reject_requests", "pk_reject_requests", "p"),
        ("reject_requests", "fk_reject_requests_source_event_id_scan_decisions", "f"),
        ("reject_requests", "ck_reject_requests_state_known", "c"),
        ("reject_requests", "ck_reject_requests_barcode_length", "c"),
        ("reject_requests", "ck_reject_requests_attempt_iff_started", "c"),
        ("reject_requests", "ck_reject_requests_result_time_iff_outcome", "c"),
        ("scan_history", "pk_scan_history", "p"),
        ("scan_history", "fk_scan_history_source_event_id_scan_decisions", "f"),
        ("scan_history", "ck_scan_history_barcode_length", "c"),
        # Revision 0006 (1.1G-M1): the traceability columns hold JSON arrays or NULL.
        ("scan_history", "ck_scan_history_camera_fields_is_array", "c"),
        ("scan_history", "ck_scan_history_camera_field_issues_is_array", "c"),
        # Revision 0007 (1.1G-M2): the fixed-field snapshot is a JSON array or NULL.
        ("scan_history", "ck_scan_history_fixed_fields_is_array", "c"),
        # Revision 0013: the recorded operator refers to an account.
        ("scan_history", "fk_scan_history_operator_user_id_user_accounts", "f"),
        # Revision 0016: the scan-time SAP snapshot.
        ("scan_history", "ck_scan_history_sap_code", "c"),
        ("scan_history", "ck_scan_history_dn_number", "c"),
        ("scan_history", "ck_scan_history_customer", "c"),
        ("scan_history", "ck_scan_history_carton_extra", "c"),
        ("history_setting_changes", "pk_history_setting_changes", "p"),
    }
    # H6: the operational records keep only their primary keys: nothing indexes a
    # Barcode in scan_decisions or reject_requests, so they cannot serve as a
    # searchable history. H3: Scan History itself is the searchable record; revision
    # 0008 (1.1G-M3-1) adds exactly one index there, for the History Barcode filter.
    # A scan recorded while History is OFF has no scan_history row, so it stays unfindable.
    assert indexes == {
        "pk_scan_decisions",
        "pk_reject_requests",
        "pk_scan_history",
        "ix_scan_history_barcode",
        "pk_history_setting_changes",
    }
    assert collations == {"reject_requests": "C", "scan_history": "C"}
    assert triggers == 0


@pytest.mark.parametrize(
    "values",
    [
        ("PASS", True, False, False),
        ("PASS", False, True, True),
        ("NO_READ", False, False, True),
        ("RED", False, False, False),
        ("GREEN", False, False, False),
        ("", False, False, False),
    ],
)
def test_database_refuses_an_inconsistent_decision(
    database: Database, values: tuple[str, bool, bool, bool]
) -> None:
    context = Context(database)
    receipt = observations.record_observation(
        database,
        ScanObservation.create(
            source_event_id=uuid.uuid4(),
            product_id=context.product_id,
            batch_id=None,
            barcode="SYN-RAW",
            camera_score=Decimal("90"),
            camera_count=12,
        ),
    )

    with pytest.raises(IntegrityError):
        with database.session() as session:
            session.execute(
                text(
                    "INSERT INTO scan_decisions (source_event_id, result, is_duplicate,"
                    " is_low_score, is_count_too_short, history_recorded)"
                    " VALUES (:id, :result, :dup, :low, :short, true)"
                ),
                {
                    "id": receipt.source_event_id,
                    "result": values[0],
                    "dup": values[1],
                    "low": values[2],
                    "short": values[3],
                },
            )

    assert _count(database, "scan_decisions") == 0


@pytest.mark.parametrize(
    "assignment",
    [
        "state = 'EXPIRED'",
        "state = 'REJECTED'",
        "state = 'DISPATCHING'",
        "state = 'DISPATCHED'",
        "dispatch_attempt_id = gen_random_uuid()",
        "dispatch_result_at = now()",
        "state = 'DISPATCHING', dispatch_attempt_id = gen_random_uuid()",
        "state = 'DISPATCHED', dispatch_attempt_id = gen_random_uuid(), dispatch_started_at = now()",
        # An empty Barcode is allowed since 0021 (the Reject Request of a NO_READ); a too long one is not.
        "barcode = repeat('x', 257)",
    ],
)
def test_database_refuses_an_inconsistent_reject_request(
    database: Database, assignment: str
) -> None:
    context = Context(database)
    red = _scan(context, "SYN-RED", score="1")
    before = _rows(database, "reject_requests", "source_event_id")

    with pytest.raises(IntegrityError):
        with database.session() as session:
            session.execute(
                text(f"UPDATE reject_requests SET {assignment} WHERE source_event_id = :id"),
                {"id": red.source_event_id},
            )

    assert _rows(database, "reject_requests", "source_event_id") == before


def test_database_refuses_orphans_and_second_rows(database: Database) -> None:
    context = Context(database)
    red = _scan(context, "SYN-RED", score="1")
    statements = [
        # A second Reject Request, decision or History row for one event.
        "INSERT INTO reject_requests (source_event_id, barcode, state) VALUES (:id, 'X', 'PENDING')",
        "INSERT INTO scan_decisions (source_event_id, result, is_duplicate, is_low_score,"
        " is_count_too_short, history_recorded) VALUES (:id, 'PASS', false, false, false, true)",
        "INSERT INTO scan_history (source_event_id, barcode, camera_score, camera_count,"
        " captured_at) VALUES (:id, 'X', 1, 1, now())",
        # Rows for an event that has no decision.
        "INSERT INTO reject_requests (source_event_id, barcode, state)"
        " VALUES (gen_random_uuid(), 'X', 'PENDING')",
        "INSERT INTO scan_history (source_event_id, barcode, camera_score, camera_count,"
        " captured_at) VALUES (gen_random_uuid(), 'X', 1, 1, now())",
        # The log's ID cannot be chosen, so an entry cannot be slipped in as "older".
        "INSERT INTO history_setting_changes (id, enabled) VALUES (0, false)",
    ]
    before = _counts(database)

    for statement in statements:
        with pytest.raises(Exception) as excinfo:
            with database.session() as session:
                session.execute(text(statement), {"id": red.source_event_id})
        assert type(excinfo.value).__name__ in ("IntegrityError", "ProgrammingError")

    assert _counts(database) == before
    assert _count(database, "history_setting_changes") == 0


# --- evaluation with stored profiles -----------------------------------------


def test_pass_when_score_and_count_equal_the_products_limits(database: Database) -> None:
    context = Context(database)

    processed = _scan(context, "SYN-PASS", score="50", count=12)

    assert processed.result is PASS
    assert processed.reasons == ()
    assert processed.barcode_claim is BarcodeClaim.FIRST_OCCURRENCE
    assert (processed.min_camera_score, processed.expected_camera_count) == (Decimal("50"), 12)
    assert processed.reject_request is None
    assert processed.replayed is False
    assert _counts(database) == {
        "global_barcodes": 1,
        "event_receipts": 1,
        "scan_decisions": 1,
        "reject_requests": 0,
        "scan_history": 1,
    }
    assert database.engine.pool.checkedout() == 0


def test_each_red_reason_alone(database: Database) -> None:
    context = Context(database)
    _scan(context, "SYN-SEEN")

    low = _scan(context, "SYN-LOW", score="49.9999", count=12)
    short = _scan(context, "SYN-SHORT", score="50", count=11)
    duplicate = _scan(context, "SYN-SEEN", score="50", count=12)

    assert (low.result, low.reasons) == (RED, (LOW,))
    assert (short.result, short.reasons) == (RED, (SHORT,))
    assert (duplicate.result, duplicate.reasons) == (RED, (DUP,))
    for processed in (low, short, duplicate):
        assert processed.reject_request is not None
        assert processed.reject_request.state is RejectState.PENDING
        assert processed.reject_request.reasons == processed.reasons
    assert _count(database, "reject_requests") == 3


def test_all_reasons_together_create_exactly_one_reject_request(database: Database) -> None:
    # RULE-MULTI.
    context = Context(database)
    _scan(context, "SYN-MULTI")

    processed = _scan(context, "SYN-MULTI", score="10", count=3)

    assert processed.result is RED
    assert processed.reasons == (DUP, LOW, SHORT)
    assert _count(database, "reject_requests") == 1
    with database.session() as session:
        flags = session.execute(
            text(
                "SELECT is_duplicate, is_low_score, is_count_too_short FROM scan_decisions"
                " WHERE source_event_id = :id"
            ),
            {"id": processed.source_event_id},
        ).one()
    assert tuple(flags) == (True, True, True)


def test_count_above_expected_is_not_a_reason(database: Database) -> None:
    # RULE-COUNT-ABOVE.
    context = Context(database)

    assert _scan(context, "SYN-ABOVE", count=500).result is PASS


def test_count_is_evaluated_as_received_never_as_the_barcode_length(database: Database) -> None:
    # RULE-COUNT-MEASURED, in both directions. Expected Count is 12.
    context = Context(database)

    long_text_short_count = _scan(context, "SYN-" + "X" * 40, count=3)
    short_text_enough_count = _scan(context, "AB", count=12)

    assert long_text_short_count.reasons == (SHORT,)
    assert short_text_enough_count.result is PASS
    assert [row["camera_count"] for row in _history(database)] == [3, 12]


def test_first_occurrence_occupies_the_key_even_when_it_is_red(database: Database) -> None:
    # STV2-SITE-BUG-001-c, DUP-REJECTED-FIRST.
    context = Context(database)

    first = _scan(context, "SYN-LOWFIRST", score="20", count=1)
    second = _scan(context, "SYN-LOWFIRST", score="90", count=12)

    assert (first.reasons, first.barcode_claim) == ((LOW, SHORT), BarcodeClaim.FIRST_OCCURRENCE)
    assert (second.reasons, second.barcode_claim) == ((DUP,), BarcodeClaim.DUPLICATE)
    assert _count(database, "global_barcodes") == 1
    assert _count(database, "reject_requests") == 2


def test_empty_read_is_no_read_with_no_key_and_one_reject_request_each(database: Database) -> None:
    # DUP-NOREAD; NOREAD-REJECT (owner decision 2026-12-15). Its Score and Count would be RED for a Barcode.
    context = Context(database)

    empty = [_scan(context, "", score="0", count=0) for _ in range(3)]

    assert [processed.result for processed in empty] == [NO_READ] * 3
    assert all(processed.reasons == () for processed in empty)
    assert all(processed.reject_request is not None for processed in empty)
    assert all(processed.reject_request.barcode == "" for processed in empty)  # type: ignore[union-attr]
    assert all(processed.reject_request.reasons == () for processed in empty)  # type: ignore[union-attr]
    assert all(processed.reject_request.state is RejectState.PENDING for processed in empty)  # type: ignore[union-attr]
    assert all(processed.barcode_claim is BarcodeClaim.NOT_APPLICABLE for processed in empty)
    assert _counts(database) == {
        "global_barcodes": 0,
        "event_receipts": 3,
        "scan_decisions": 3,
        "reject_requests": 3,
        "scan_history": 3,
    }
    assert [row["barcode"] for row in _history(database)] == ["", "", ""]


def test_two_products_in_one_batch_are_each_judged_by_their_own_profile(
    database: Database,
) -> None:
    # RULE-PRODUCT-THRESHOLD, RULE-PRODUCT-COUNT, RULE-THRESHOLD-NOT-30, RULE-MIXED-BATCH.
    context = Context(database)
    lenient = context.product("P-lenient", score="10", count=5)
    strict = context.product("P-strict", score="70", count=20)

    by_lenient = _scan(context, "SYN-A", product_id=lenient, score="40", count=8)
    by_strict = _scan(context, "SYN-B", product_id=strict, score="40", count=8)
    below_thirty = _scan(context, "SYN-C", product_id=lenient, score="29", count=8)
    above_thirty = _scan(context, "SYN-D", product_id=strict, score="31", count=20)

    assert by_lenient.result is PASS
    assert by_strict.reasons == (LOW, SHORT)
    # 30 decides nothing: 29 passes one Product, 31 fails the other.
    assert below_thirty.result is PASS
    assert above_thirty.reasons == (LOW,)
    assert {by_lenient.batch_id, by_strict.batch_id} == {context.batch_id}
    assert (by_strict.min_camera_score, by_strict.expected_camera_count) == (Decimal("70"), 20)
    assert by_lenient.profile_version_id != by_strict.profile_version_id


# --- global uniqueness, unchanged from Phase 1.1D ----------------------------


def test_site_bug_001_same_factory_same_batch_same_barcode(database: Database) -> None:
    # STV2-SITE-BUG-001: the second of two independent scans is a duplicate with
    # exactly one Reject Request.
    context = Context(database)

    first = _scan(context, "SYN-SITE-001")
    second = _scan(context, "SYN-SITE-001")

    assert first.source_event_id != second.source_event_id
    assert (first.result, second.result) == (PASS, RED)
    assert second.reasons == (DUP,)
    assert _count(database, "reject_requests") == 1
    assert reject_dispatch.get_reject_request(database, second.source_event_id).barcode == (
        "SYN-SITE-001"
    )


def test_duplicate_across_products_batches_and_factories(database: Database) -> None:
    # DUP-PRODUCT, DUP-NEWBATCH, DUP-FACTORY.
    context, other_factory = Context(database, "1"), Context(database, "2")
    other_product = context.product("P1-other", score="10", count=1)
    other_batch = context.batch("B1-other")
    assert _scan(context, "SYN-GLOBAL").result is PASS

    later = [
        _scan(context, "SYN-GLOBAL", product_id=other_product),
        _scan(context, "SYN-GLOBAL", batch_id=other_batch),
        _scan(context, "SYN-GLOBAL", batch_id=None),
        _scan(other_factory, "SYN-GLOBAL"),
    ]

    assert [processed.reasons for processed in later] == [(DUP,)] * 4
    assert _count(database, "global_barcodes") == 1
    assert _count(database, "reject_requests") == 4


def test_exact_comparison_is_unchanged(database: Database) -> None:
    # DUP-EXACT, through the scan path.
    context = Context(database)
    distinct = ["ABC", "abc", "0012", "12", "A1", "A1 ", " A1", "é", "é"]

    first = [_scan(context, barcode).result for barcode in distinct]
    again = [_scan(context, barcode).reasons for barcode in distinct]

    assert first == [PASS] * len(distinct)
    assert again == [(DUP,)] * len(distinct)
    with database.session() as session:
        kept = set(session.execute(text("SELECT barcode FROM reject_requests")).scalars())
    # The Reject Requests keep the Barcodes exactly as received.
    assert kept == set(distinct)


def test_scan_events_and_observations_share_one_key_store(database: Database) -> None:
    context = Context(database)
    observed = observations.record_observation(
        database,
        ScanObservation.create(
            source_event_id=uuid.uuid4(),
            product_id=context.product_id,
            batch_id=None,
            barcode="SYN-SHARED",
            camera_score=Decimal("90"),
            camera_count=12,
        ),
    )

    scanned = _scan(context, "SYN-SHARED")

    assert observed.barcode_claim is BarcodeClaim.FIRST_OCCURRENCE
    assert scanned.reasons == (DUP,)
    # The observation left no decision: it was never evaluated.
    assert _count(database, "event_receipts") == 2
    assert _count(database, "scan_decisions") == 1


# --- profile version ---------------------------------------------------------


def test_profile_version_is_fixed_at_first_processing_and_kept_on_replay(
    database: Database,
) -> None:
    # RULE-PROFILE-VERSION. Minimum Score 50: a Score of 60 passes.
    context = Context(database)
    event = _event(context, "SYN-VERSION", score="60")
    original = scan_events.process_scan_event(database, event)

    # A stricter version takes over: 60 would now be LOW_SCORE.
    stricter = _profile(database, context.product_id, "80", 30)
    replay = scan_events.process_scan_event(database, event)
    fetched = scan_events.get_scan_event(database, event.observation.source_event_id)

    for processed in (replay, fetched):
        assert processed.replayed is True
        assert processed.result is PASS
        assert processed.profile_version_id == original.profile_version_id != stricter
        assert (processed.min_camera_score, processed.expected_camera_count) == (Decimal("50"), 12)
    assert _count(database, "reject_requests") == 0
    # A new event is judged by the version in force when it is first processed.
    later = _scan(context, "SYN-VERSION-2", score="60", count=12)
    assert later.profile_version_id == stricter
    assert later.reasons == (LOW, SHORT)


def test_red_event_stays_red_when_a_later_profile_would_pass_it(database: Database) -> None:
    context = Context(database)
    event = _event(context, "SYN-STAYS-RED", score="40", count=10)
    original = scan_events.process_scan_event(database, event)

    _profile(database, context.product_id, "1", 1)
    replay = scan_events.process_scan_event(database, event)

    assert original.reasons == replay.reasons == (LOW, SHORT)
    assert replay.reject_request is not None
    assert _count(database, "reject_requests") == 1


def test_profile_of_another_product_is_never_used(
    database: Database, monkeypatch: pytest.MonkeyPatch
) -> None:
    context = Context(database)
    other_product = context.product("P-other", score="1", count=1)
    with database.session() as session:
        foreign_version = session.execute(
            text("SELECT id FROM barcode_profile_versions WHERE product_id = :p"),
            {"p": other_product},
        ).scalar_one()
    real_claim = scan_events.claim_in_transaction

    def claim_naming_a_foreign_profile(*args: object, **kwargs: object) -> object:
        recorded = real_claim(*args, **kwargs)  # type: ignore[arg-type]
        return observations.RecordedObservation(
            **{**recorded.__dict__, "profile_version_id": foreign_version}
        )

    monkeypatch.setattr(scan_events, "claim_in_transaction", claim_naming_a_foreign_profile)

    # Refused outright, and the whole transaction with it.
    with pytest.raises(RuntimeError, match="does not belong to the product"):
        _scan(context, "SYN-FOREIGN", score="5", count=5)

    assert _counts(database) == dict.fromkeys(ALL_STORES, 0)


# --- context refusals --------------------------------------------------------


def test_unusable_context_is_refused_and_writes_nothing(database: Database) -> None:
    context, other_factory = Context(database), Context(database, "2")
    without_profile = configuration.create_product(
        database, factory_id=context.factory_id, code="P-none", name="Synthetic, no profile"
    ).id

    with pytest.raises(configuration.ProductNotFoundError):
        _scan(context, "SYN-X", product_id=uuid.uuid4())
    with pytest.raises(observations.ProductContextNotUsableError):
        _scan(context, "SYN-X", product_id=without_profile)
    with pytest.raises(batches.BatchNotFoundError):
        _scan(context, "SYN-X", batch_id=uuid.uuid4())
    with pytest.raises(batches.ProductFactoryMismatchError):
        _scan(context, "SYN-X", batch_id=other_factory.batch_id)

    # No decision of any kind: not PASS, not RED, no Reject Request, no key.
    assert _counts(database) == dict.fromkeys(ALL_STORES, 0)
    assert _scan(context, "SYN-X").result is PASS


def test_batch_is_optional_and_the_association_is_not_a_whitelist(database: Database) -> None:
    # P-12 and P-13 are open: no lifecycle, no restriction by association.
    context = Context(database)
    assert _count(database, "batch_products") == 0

    with_batch = _scan(context, "SYN-WITH")
    without_batch = _scan(context, "SYN-WITHOUT", batch_id=None)

    assert (with_batch.result, with_batch.batch_id) == (PASS, context.batch_id)
    assert (without_batch.result, without_batch.batch_id) == (PASS, None)


# --- replay and conflict -----------------------------------------------------


def test_replay_returns_the_original_outcome_and_writes_nothing(database: Database) -> None:
    # DUP-RETRY, for PASS, RED and NO_READ.
    context = Context(database)
    passing = _event(context, "SYN-REPLAY")
    red = _event(context, "SYN-REPLAY", score="1")
    empty = _event(context, "")
    originals = [scan_events.process_scan_event(database, e) for e in (passing, red, empty)]
    before = _snapshot(database)

    for _ in range(3):
        replays = [scan_events.process_scan_event(database, e) for e in (passing, red, empty)]

        assert [r.replayed for r in replays] == [True] * 3
        assert [r.result for r in replays] == [PASS, RED, NO_READ]
        assert replays[1].reasons == (DUP, LOW)
        for original, replay in zip(originals, replays, strict=True):
            assert replay == scan_events.ProcessedScan(**{**original.__dict__, "replayed": True})

    # No new History row, no second Reject Request, no change at all.
    assert _snapshot(database) == before
    assert _count(database, "reject_requests") == 2  # the RED's and the NO_READ's


def test_replay_after_a_restart(database: Database) -> None:
    # STV2-SITE-BUG-001-b.
    assert TEST_DATABASE_URL is not None
    context = Context(database)
    event = _event(context, "SYN-RESTART", score="1")
    original = scan_events.process_scan_event(database, event)

    restarted = Database(TEST_DATABASE_URL)
    try:
        replay = scan_events.process_scan_event(restarted, event)
        independent = scan_events.process_scan_event(restarted, _event(context, "SYN-RESTART"))
    finally:
        restarted.dispose()

    assert (replay.replayed, replay.reasons) == (True, original.reasons)
    assert independent.reasons == (DUP,)
    assert _count(database, "reject_requests") == 2


def test_same_event_with_changed_content_is_a_conflict_and_changes_nothing(
    database: Database,
) -> None:
    context = Context(database)
    other_product = context.product("P-other")
    event = uuid.uuid4()
    _scan(context, "SYN-ORIGINAL", event=event)
    before = _snapshot(database)

    changed: list[dict[str, object]] = [
        {"barcode": "SYN-CHANGED"},
        {"barcode": ""},
        {"product_id": other_product},
        {"batch_id": None},
        {"score": "1"},
        {"count": 1},
        {"captured_at": CAPTURED + timedelta(seconds=1)},
    ]
    for changes in changed:
        barcode = changes.pop("barcode", "SYN-ORIGINAL")
        with pytest.raises(observations.IdempotencyConflictError):
            _scan(context, barcode, event=event, **changes)  # type: ignore[arg-type]

    # Not even the changed, would-be RED content left a Reject Request.
    assert _snapshot(database) == before
    assert _scan(context, "SYN-ORIGINAL", event=event).replayed is True


def test_same_instant_written_differently_is_a_replay(database: Database) -> None:
    context = Context(database)
    event = uuid.uuid4()
    local = CAPTURED.astimezone(tz=None)

    original = _scan(context, "SYN-INSTANT", event=event, score="90")
    replay = _scan(context, "SYN-INSTANT", event=event, score="90.0", captured_at=local)

    assert (original.replayed, replay.replayed) == (False, True)


def test_scan_events_and_observations_never_replay_each_other(database: Database) -> None:
    context = Context(database)
    scan_event = _event(context, "SYN-KIND-A")
    observation = ScanObservation.create(
        source_event_id=uuid.uuid4(),
        product_id=context.product_id,
        batch_id=context.batch_id,
        barcode="SYN-KIND-B",
        camera_score=Decimal("90"),
        camera_count=12,
    )
    scan_events.process_scan_event(database, scan_event)
    observations.record_observation(database, observation)
    before = _snapshot(database)

    # The same ID and the same observation content, sent as the other kind.
    with pytest.raises(observations.IdempotencyConflictError):
        observations.record_observation(database, scan_event.observation)
    with pytest.raises(observations.IdempotencyConflictError):
        scan_events.process_scan_event(
            database, ScanEvent(observation=observation, captured_at=CAPTURED)
        )
    # An observation is not a scan event: it has no decision to return.
    with pytest.raises(scan_events.ScanEventNotFoundError):
        scan_events.get_scan_event(database, observation.source_event_id)

    assert _snapshot(database) == before
    # Each still replays as its own kind.
    assert scan_events.process_scan_event(database, scan_event).replayed is True
    assert observations.record_observation(database, observation).replayed is True


# --- History ON / OFF --------------------------------------------------------


def test_history_is_on_when_nothing_was_ever_recorded(database: Database) -> None:
    context = Context(database)

    setting = history_setting.get_history_setting(database)
    processed = _scan(context, "SYN-DEFAULT")

    assert (setting.enabled, setting.changed_at) == (True, None)
    assert _count(database, "history_setting_changes") == 0
    assert processed.history_recorded is True
    assert _count(database, "scan_history") == 1


def test_history_row_holds_the_scan_exactly_as_received(database: Database) -> None:
    # RULE-RAW.
    context = Context(database)

    processed = _scan(context, " syn-RAW 007 ", score="42.50", count=7)

    assert _history(database) == [
        {
            "source_event_id": processed.source_event_id,
            "barcode": " syn-RAW 007 ",
            "camera_score": Decimal("42.50"),
            "camera_count": 7,
            "captured_at": CAPTURED,
        }
    ]


def test_history_repeats_are_all_kept_with_one_key(database: Database) -> None:
    # HIST-REPEAT.
    context = Context(database)

    for _ in range(3):
        _scan(context, "SYN-REPEAT")

    assert [row["barcode"] for row in _history(database)] == ["SYN-REPEAT"] * 3
    assert _count(database, "global_barcodes") == 1


def test_history_on_off_on(database: Database) -> None:
    # STV2-SITE-BUG-001-a and -e, DUP-HISTORY-OFF, HIST-OFF.
    context = Context(database)
    while_on = _scan(context, "SYN-SWITCH")
    history_before_off = _history(database)

    off = history_setting.set_history_setting(database, enabled=False)
    duplicate_while_off = _scan(context, "SYN-SWITCH")
    pass_while_off = _scan(context, "SYN-OFF-PASS")
    empty_while_off = _scan(context, "")

    assert off.enabled is False and off.changed_at is not None
    assert [p.history_recorded for p in (duplicate_while_off, pass_while_off, empty_while_off)] == [
        False
    ] * 3
    # Duplicate detection is unaffected by the switch.
    assert duplicate_while_off.reasons == (DUP,)
    assert pass_while_off.result is PASS
    assert empty_while_off.result is NO_READ
    # No new History row, and none deleted.
    assert _history(database) == history_before_off
    # Everything else was written exactly as with History on.
    assert _counts(database) == {
        "global_barcodes": 2,
        "event_receipts": 4,
        "scan_decisions": 4,
        "reject_requests": 2,  # the DUPLICATE and the NO_READ
        "scan_history": 1,
    }

    on = history_setting.set_history_setting(database, enabled=True)
    after_on = _scan(context, "SYN-OFF-PASS")

    assert on.enabled is True
    # Still a duplicate of the scan made while History was off.
    assert (after_on.reasons, after_on.history_recorded) == ((DUP,), True)
    assert [row["source_event_id"] for row in _history(database)] == [
        while_on.source_event_id,
        after_on.source_event_id,
    ]
    # Nothing is back-filled for the period it was off.
    assert _count(database, "scan_history") == 2
    with database.session() as session:
        flags = list(
            session.execute(
                text("SELECT history_recorded FROM scan_decisions ORDER BY created_at")
            ).scalars()
        )
    assert flags == [True, False, False, False, True]


def test_history_off_red_reject_request_keeps_the_original_barcode(database: Database) -> None:
    context = Context(database)
    history_setting.set_history_setting(database, enabled=False)

    processed = _scan(context, " syn-Kept 0042 ", score="1", count=1)

    assert processed.history_recorded is False
    assert _count(database, "scan_history") == 0
    request = reject_dispatch.get_reject_request(database, processed.source_event_id)
    assert request.barcode == " syn-Kept 0042 "
    assert request.reasons == (LOW, SHORT)
    assert request.state is RejectState.PENDING
    # The decision and the receipt hold no Barcode text, Score or Count.
    for table in ("scan_decisions", "event_receipts"):
        for row in _rows(database, table, "source_event_id"):
            assert not any("syn-Kept" in str(value) for value in row)


def test_replay_does_not_depend_on_history(database: Database) -> None:
    context = Context(database)
    history_setting.set_history_setting(database, enabled=False)
    event = _event(context, "SYN-NO-HISTORY", score="1")
    original = scan_events.process_scan_event(database, event)

    # The switch changes between the original and the replay.
    history_setting.set_history_setting(database, enabled=True)
    replay = scan_events.process_scan_event(database, event)

    assert replay == scan_events.ProcessedScan(**{**original.__dict__, "replayed": True})
    # The replay did not add the History row the original did not write.
    assert replay.history_recorded is False
    assert _count(database, "scan_history") == 0


def test_history_setting_log_is_append_only_and_skips_no_op_changes(database: Database) -> None:
    for enabled in (True, False, False, True, True, False):
        history_setting.set_history_setting(database, enabled=enabled)

    with database.session() as session:
        log = [
            tuple(row)
            for row in session.execute(
                text("SELECT enabled, changed_at IS NOT NULL FROM history_setting_changes ORDER BY id")
            )
        ]
    # The first True changed nothing (History was already on) and is not logged.
    assert log == [(False, True), (True, True), (False, True)]
    assert history_setting.get_history_setting(database).enabled is False


def test_changing_history_touches_no_other_store(database: Database) -> None:
    # DUP-NO-REUSE for the switch.
    context = Context(database)
    _scan(context, "SYN-KEEP-1", score="1")
    _scan(context, "SYN-KEEP-2")
    _scan(context, "")
    before = _snapshot(database)

    for enabled in (False, True, False, True):
        history_setting.set_history_setting(database, enabled=enabled)

    assert _snapshot(database) == before


def test_history_used_by_a_scan_is_consistent_within_its_transaction(database: Database) -> None:
    # The switch is turned off while a scan's transaction is open, after that
    # scan read the setting: the scan is still recorded entirely as "on".
    context = Context(database)
    event = _event(context, "SYN-MIDFLIGHT")

    with database.transaction() as session:
        processed = scan_events.process_in_transaction(session, event)
        history_setting.set_history_setting(database, enabled=False)

    assert processed.history_recorded is True
    assert _count(database, "scan_history") == 1
    with database.session() as session:
        mismatches = session.execute(
            text(
                "SELECT count(*) FROM scan_decisions d"
                " WHERE d.history_recorded <> EXISTS"
                " (SELECT 1 FROM scan_history h WHERE h.source_event_id = d.source_event_id)"
            )
        ).scalar_one()
    assert mismatches == 0
    assert _scan(context, "SYN-AFTER").history_recorded is False


# --- rollback, failed commit, unknown commit ---------------------------------


def test_rolled_back_transaction_leaves_nothing(database: Database) -> None:
    context = Context(database)
    _scan(context, "SYN-ROLLBACK")
    before = _snapshot(database)
    red = _event(context, "SYN-ROLLBACK", score="1")

    with pytest.raises(RuntimeError, match="synthetic"):
        with database.transaction() as session:
            inside = scan_events.process_in_transaction(session, red)
            assert inside.reject_request is not None
            assert session.execute(text("SELECT count(*) FROM reject_requests")).scalar_one() == 1
            raise RuntimeError("synthetic failure after the decision")

    # No receipt, decision, Reject Request or History row from that transaction.
    assert _snapshot(database) == before
    assert reject_dispatch.list_warnings(database).total_count == 0
    processed = scan_events.process_scan_event(database, red)
    assert (processed.replayed, processed.reasons) == (False, (DUP, LOW))


def test_failure_while_writing_the_decision_does_not_keep_the_barcode_claim(
    database: Database, monkeypatch: pytest.MonkeyPatch
) -> None:
    context = Context(database)

    def broken_evaluation(**kwargs: object) -> None:
        raise RuntimeError("synthetic evaluation failure")

    monkeypatch.setattr(scan_events, "evaluate", broken_evaluation)
    with pytest.raises(RuntimeError, match="synthetic"):
        _scan(context, "SYN-PARTIAL")
    monkeypatch.undo()

    # The claim was made inside the same transaction and went with it.
    assert _counts(database) == dict.fromkeys(ALL_STORES, 0)
    assert _scan(context, "SYN-PARTIAL").result is PASS


def test_commit_rejected_by_the_server_leaves_nothing(database: Database) -> None:
    # DB-COMMIT-FAIL: a known failure; no Reject Request exists to dispatch.
    context = Context(database)
    red = _event(context, "SYN-COMMIT-FAIL", score="1")

    with pytest.raises(DatabaseTransactionError):
        with database.transaction() as session:
            scan_events.process_in_transaction(session, red)
            session.execute(
                text(
                    "CREATE TEMPORARY TABLE stv2_scratch (code integer,"
                    " CONSTRAINT stv2_scratch_code UNIQUE (code) DEFERRABLE INITIALLY DEFERRED)"
                    " ON COMMIT DROP"
                )
            )
            session.execute(text("INSERT INTO stv2_scratch VALUES (1), (1)"))

    assert _counts(database) == dict.fromkeys(ALL_STORES, 0)
    assert reject_dispatch.list_warnings(database).total_count == 0
    assert database.engine.pool.checkedout() == 0


def _terminate_own_backend(database: Database, session: Session) -> None:
    backend_pid = session.execute(text("SELECT pg_backend_pid()")).scalar_one()
    with database.session() as other:
        assert other.execute(
            text("SELECT pg_terminate_backend(:pid)"), {"pid": backend_pid}
        ).scalar_one()


def test_connection_lost_at_commit_is_unknown_and_the_same_event_settles_it(
    database: Database, monkeypatch: pytest.MonkeyPatch
) -> None:
    context = Context(database)
    red = _event(context, "SYN-UNKNOWN", score="1")
    real = scan_events.process_in_transaction

    def process_then_lose_the_connection(session: Session, event: ScanEvent, **kwargs: object) -> object:
        processed = real(session, event, **kwargs)
        _terminate_own_backend(database, session)
        return processed

    monkeypatch.setattr(scan_events, "process_in_transaction", process_then_lose_the_connection)

    # Unknown: not a failure, not a result, and nothing to dispatch.
    with pytest.raises(DatabaseCommitOutcomeUnknownError):
        scan_events.process_scan_event(database, red)

    monkeypatch.undo()
    settled = scan_events.process_scan_event(database, red)

    assert (settled.result, settled.reasons) == (RED, (LOW,))
    assert _counts(database) == {
        "global_barcodes": 1,
        "event_receipts": 1,
        "scan_decisions": 1,
        "reject_requests": 1,
        "scan_history": 1,
    }


class _AnswerLost:
    """A Database whose COMMIT succeeds on the server while its answer is lost."""

    def __init__(self, database: Database, *, lookups_fail: bool = False) -> None:
        self._database = database
        self._lookups_fail = lookups_fail

    def transaction(self):  # type: ignore[no-untyped-def]
        database = self._database

        class _Transaction:
            def __enter__(self) -> Session:
                self._inner = database.transaction()
                return self._inner.__enter__()

            def __exit__(self, *exc_info: object) -> None:
                self._inner.__exit__(*exc_info)  # type: ignore[arg-type]
                if exc_info[0] is None:
                    raise DatabaseCommitOutcomeUnknownError()

        return _Transaction()

    def session(self):  # type: ignore[no-untyped-def]
        if self._lookups_fail:
            raise DatabaseUnavailableError()
        return self._database.session()


def test_commit_that_succeeded_without_an_answer_is_reconciled_by_event_id(
    database: Database,
) -> None:
    context = Context(database)
    _scan(context, "SYN-LOST-ANSWER")
    red = _event(context, "SYN-LOST-ANSWER", score="1")

    processed = scan_events.process_scan_event(_AnswerLost(database), red)  # type: ignore[arg-type]

    # The committed outcome, found by source_event_id.
    assert (processed.result, processed.reasons) == (RED, (DUP, LOW))
    assert processed.reject_request is not None
    assert processed.reject_request.state is RejectState.PENDING
    assert _count(database, "reject_requests") == 1


def test_unsettled_unknown_outcome_is_settled_by_the_same_event_not_duplicated(
    database: Database,
) -> None:
    context = Context(database)
    event = _event(context, "SYN-UNSETTLED")

    with pytest.raises(DatabaseCommitOutcomeUnknownError):
        scan_events.process_scan_event(
            _AnswerLost(database, lookups_fail=True),  # type: ignore[arg-type]
            event,
        )

    # The caller sends the same event again: its original PASS, not a duplicate
    # of itself, and still no Reject Request.
    settled = scan_events.process_scan_event(database, event)

    assert (settled.result, settled.replayed) == (PASS, True)
    assert _count(database, "reject_requests") == 0
    assert _count(database, "scan_history") == 1


# --- concurrency -------------------------------------------------------------


def test_concurrent_scans_of_one_barcode_yield_one_pass_and_one_request_each_for_the_rest(
    database: Database,
) -> None:
    # STV2-SITE-BUG-001-d, DUP-CONCURRENT.
    contexts = [Context(database, "1"), Context(database, "2")]
    events = [_event(contexts[i % 2], "SYN-RACE") for i in range(8)]
    barrier = threading.Barrier(len(events))

    def attempt(event: ScanEvent) -> scan_events.ProcessedScan:
        barrier.wait(timeout=10)
        return scan_events.process_scan_event(database, event)

    with ThreadPoolExecutor(max_workers=len(events)) as pool:
        processed = list(pool.map(attempt, events))

    assert sorted(p.result.value for p in processed) == ["PASS"] + ["RED"] * 7
    assert all(p.reasons == (DUP,) for p in processed if p.result is RED)
    assert _counts(database) == {
        "global_barcodes": 1,
        "event_receipts": 8,
        "scan_decisions": 8,
        "reject_requests": 7,
        "scan_history": 8,
    }
    assert database.engine.pool.checkedout() == 0


def test_concurrent_submissions_of_one_red_event_create_one_reject_request(
    database: Database,
) -> None:
    context = Context(database)
    event = _event(context, "SYN-SAME-EVENT", score="1")
    barrier = threading.Barrier(6)

    def attempt(_: int) -> scan_events.ProcessedScan:
        barrier.wait(timeout=10)
        return scan_events.process_scan_event(database, event)

    with ThreadPoolExecutor(max_workers=6) as pool:
        processed = list(pool.map(attempt, range(6)))

    assert [p.reasons for p in processed] == [(LOW,)] * 6
    assert sorted(p.replayed for p in processed) == [False] + [True] * 5
    assert _counts(database) == {
        "global_barcodes": 1,
        "event_receipts": 1,
        "scan_decisions": 1,
        "reject_requests": 1,
        "scan_history": 1,
    }


@pytest.mark.parametrize(("first_fails", "expected"), [(True, PASS), (False, RED)])
def test_waiting_scan_follows_the_fate_of_the_transaction_ahead_of_it(
    database: Database, first_fails: bool, expected: ScanResult
) -> None:
    # DUP-CONCURRENT-ROLLBACK when the first fails.
    context = Context(database)
    ahead, behind = _event(context, "SYN-WAIT"), _event(context, "SYN-WAIT")
    claimed, release = threading.Event(), threading.Event()

    def hold() -> None:
        with database.transaction() as session:
            assert scan_events.process_in_transaction(session, ahead).result is PASS
            claimed.set()
            assert release.wait(timeout=20)
            if first_fails:
                raise RuntimeError("synthetic failure of the transaction ahead")

    with ThreadPoolExecutor(max_workers=2) as pool:
        holder = pool.submit(hold)
        assert claimed.wait(timeout=10)
        waiter = pool.submit(scan_events.process_scan_event, database, behind)
        _wait_until_blocked(database)
        release.set()
        processed = waiter.result(timeout=20)
        if first_fails:
            with pytest.raises(RuntimeError, match="synthetic"):
                holder.result(timeout=20)
        else:
            holder.result(timeout=20)

    assert processed.result is expected
    assert _count(database, "global_barcodes") == 1
    # No Reject Request remains from a failed transaction.
    assert _count(database, "reject_requests") == (0 if first_fails else 1)
    assert _count(database, "scan_decisions") == (1 if first_fails else 2)


# --- Reject dispatch state ---------------------------------------------------


def _red(context: Context, barcode: str = "SYN-RED") -> uuid.UUID:
    processed = _scan(context, barcode, score="1")
    assert processed.reject_request is not None
    return processed.source_event_id


def test_reject_request_starts_pending_and_is_a_warning(database: Database) -> None:
    context = Context(database)
    event_id = _red(context)

    request = reject_dispatch.get_reject_request(database, event_id)

    assert request.state is RejectState.PENDING
    assert request.warning == "NOT_DISPATCHED"
    assert request.barcode == "SYN-RED"
    assert (request.dispatch_attempt_id, request.dispatch_started_at, request.dispatch_result_at) == (
        None,
        None,
        None,
    )
    assert reject_dispatch.list_warnings(database) == reject_dispatch.WarningsPage(
        items=(request,), total_count=1, has_more=False, next_cursor=None
    )


@pytest.mark.parametrize(
    ("outcome", "warning"),
    [
        (RejectState.DISPATCHED, None),
        (RejectState.DISPATCH_FAILED, "DISPATCH_FAILED"),
        (RejectState.UNCERTAIN, "OUTCOME_UNCERTAIN"),
    ],
)
def test_start_then_result(database: Database, outcome: RejectState, warning: str | None) -> None:
    context = Context(database)
    event_id, attempt = _red(context), uuid.uuid4()

    started, authorised = reject_dispatch.start_dispatch(
        database, source_event_id=event_id, attempt_id=attempt
    )
    finished = reject_dispatch.record_dispatch_result(
        database, source_event_id=event_id, attempt_id=attempt, outcome=outcome
    )

    assert authorised is True
    assert started.state is RejectState.DISPATCHING
    # Until a result arrives the outcome is uncertain.
    assert started.warning == "OUTCOME_UNCERTAIN"
    assert started.dispatch_attempt_id == attempt
    assert started.dispatch_started_at is not None and started.dispatch_result_at is None
    assert (finished.state, finished.warning) == (outcome, warning)
    assert finished.dispatch_started_at == started.dispatch_started_at
    assert finished.dispatch_result_at is not None
    assert finished.barcode == "SYN-RED" and finished.reasons == (LOW,)
    listed = [r.source_event_id for r in reject_dispatch.list_warnings(database).items]
    assert listed == ([] if warning is None else [event_id])


def test_same_attempt_gets_the_same_authorisation_and_no_other_attempt_gets_one(
    database: Database,
) -> None:
    context = Context(database)
    event_id, attempt, other = _red(context), uuid.uuid4(), uuid.uuid4()

    first = reject_dispatch.start_dispatch(database, source_event_id=event_id, attempt_id=attempt)
    # The client whose first answer was lost asks again: still its one attempt.
    repeated = reject_dispatch.start_dispatch(database, source_event_id=event_id, attempt_id=attempt)
    stranger = reject_dispatch.start_dispatch(database, source_event_id=event_id, attempt_id=other)

    assert (first[1], repeated[1], stranger[1]) == (True, True, False)
    assert repeated[0] == first[0] == stranger[0]
    # The request still names the first attempt only.
    assert stranger[0].dispatch_attempt_id == attempt


@pytest.mark.parametrize(
    "outcome", [RejectState.DISPATCHED, RejectState.DISPATCH_FAILED, RejectState.UNCERTAIN]
)
def test_nothing_is_authorised_after_an_outcome_was_recorded(
    database: Database, outcome: RejectState
) -> None:
    # No resend: not after success, not after a failure, not after uncertainty.
    context = Context(database)
    event_id, attempt = _red(context), uuid.uuid4()
    reject_dispatch.start_dispatch(database, source_event_id=event_id, attempt_id=attempt)
    finished = reject_dispatch.record_dispatch_result(
        database, source_event_id=event_id, attempt_id=attempt, outcome=outcome
    )

    for candidate in (attempt, uuid.uuid4()):
        request, authorised = reject_dispatch.start_dispatch(
            database, source_event_id=event_id, attempt_id=candidate
        )
        assert authorised is False
        assert request == finished


def test_concurrent_starts_authorise_exactly_one_attempt(database: Database) -> None:
    context = Context(database)
    event_id = _red(context)
    attempts = [uuid.uuid4() for _ in range(8)]
    barrier = threading.Barrier(len(attempts))

    def start(attempt: uuid.UUID) -> tuple[reject_dispatch.RejectRequestView, bool]:
        barrier.wait(timeout=10)
        return reject_dispatch.start_dispatch(database, source_event_id=event_id, attempt_id=attempt)

    with ThreadPoolExecutor(max_workers=len(attempts)) as pool:
        answers = list(pool.map(start, attempts))

    authorised = [attempt for attempt, (_, ok) in zip(attempts, answers, strict=True) if ok]
    assert len(authorised) == 1
    stored = reject_dispatch.get_reject_request(database, event_id)
    assert stored.dispatch_attempt_id == authorised[0]
    assert all(request.dispatch_attempt_id == authorised[0] for request, _ in answers)
    assert database.engine.pool.checkedout() == 0


def test_result_rules(database: Database) -> None:
    context = Context(database)
    event_id, attempt = _red(context), uuid.uuid4()
    result = reject_dispatch.record_dispatch_result

    # Never started: there is nothing to report on.
    with pytest.raises(reject_dispatch.DispatchNotStartedError):
        result(database, source_event_id=event_id, attempt_id=attempt, outcome=RejectState.DISPATCHED)
    reject_dispatch.start_dispatch(database, source_event_id=event_id, attempt_id=attempt)
    # Another attempt cannot report for this one.
    with pytest.raises(reject_dispatch.DispatchAttemptMismatchError):
        result(
            database,
            source_event_id=event_id,
            attempt_id=uuid.uuid4(),
            outcome=RejectState.DISPATCHED,
        )
    # Not an outcome a client may report.
    for invalid in (RejectState.PENDING, RejectState.DISPATCHING):
        with pytest.raises(ValueError, match="outcome must be"):
            result(database, source_event_id=event_id, attempt_id=attempt, outcome=invalid)
    assert reject_dispatch.get_reject_request(database, event_id).state is RejectState.DISPATCHING

    recorded = result(
        database, source_event_id=event_id, attempt_id=attempt, outcome=RejectState.UNCERTAIN
    )
    # The same report again changes nothing.
    again = result(
        database, source_event_id=event_id, attempt_id=attempt, outcome=RejectState.UNCERTAIN
    )
    # An uncertain outcome is never upgraded afterwards, and a recorded one never replaced.
    for different in (RejectState.DISPATCHED, RejectState.DISPATCH_FAILED):
        with pytest.raises(reject_dispatch.DispatchResultConflictError):
            result(database, source_event_id=event_id, attempt_id=attempt, outcome=different)

    assert again == recorded
    assert reject_dispatch.get_reject_request(database, event_id) == recorded


def test_concurrent_conflicting_results_record_exactly_one(database: Database) -> None:
    context = Context(database)
    event_id, attempt = _red(context), uuid.uuid4()
    reject_dispatch.start_dispatch(database, source_event_id=event_id, attempt_id=attempt)
    outcomes = [RejectState.DISPATCHED, RejectState.DISPATCH_FAILED, RejectState.UNCERTAIN] * 2
    barrier = threading.Barrier(len(outcomes))

    def report(outcome: RejectState) -> str:
        barrier.wait(timeout=10)
        try:
            return reject_dispatch.record_dispatch_result(
                database, source_event_id=event_id, attempt_id=attempt, outcome=outcome
            ).state.value
        except reject_dispatch.DispatchResultConflictError:
            return "conflict"

    with ThreadPoolExecutor(max_workers=len(outcomes)) as pool:
        answers = list(pool.map(report, outcomes))

    stored = reject_dispatch.get_reject_request(database, event_id).state.value
    # The two reports of the winning outcome succeed; the other four conflict.
    assert sorted(answers) == sorted([stored] * 2 + ["conflict"] * 4)


def test_unknown_requests_and_pass_events_have_no_reject_request(database: Database) -> None:
    context = Context(database)
    passing = _scan(context, "SYN-PASS")
    empty = _scan(context, "")

    # A NO_READ has one (owner decision 2026-12-15).
    assert reject_dispatch.get_reject_request(database, empty.source_event_id).state is RejectState.PENDING
    for event_id in (passing.source_event_id, uuid.uuid4()):
        with pytest.raises(reject_dispatch.RejectRequestNotFoundError):
            reject_dispatch.get_reject_request(database, event_id)
        with pytest.raises(reject_dispatch.RejectRequestNotFoundError):
            reject_dispatch.start_dispatch(
                database, source_event_id=event_id, attempt_id=uuid.uuid4()
            )
        with pytest.raises(reject_dispatch.RejectRequestNotFoundError):
            reject_dispatch.record_dispatch_result(
                database,
                source_event_id=event_id,
                attempt_id=uuid.uuid4(),
                outcome=RejectState.DISPATCHED,
            )


def test_rolled_back_start_authorises_nothing_durable(database: Database) -> None:
    # An authorisation the client never received a committed answer for.
    context = Context(database)
    event_id, lost, attempt = _red(context), uuid.uuid4(), uuid.uuid4()
    real_view = reject_dispatch._view

    def view_then_fail(session: Session, request: object) -> object:
        real_view(session, request)  # type: ignore[arg-type]
        raise RuntimeError("synthetic failure before the start was committed")

    with pytest.MonkeyPatch.context() as patch:
        patch.setattr(reject_dispatch, "_view", view_then_fail)
        with pytest.raises(RuntimeError, match="synthetic"):
            reject_dispatch.start_dispatch(database, source_event_id=event_id, attempt_id=lost)

    assert reject_dispatch.get_reject_request(database, event_id).state is RejectState.PENDING
    # A committed start is still possible, and it is the one that counts.
    request, authorised = reject_dispatch.start_dispatch(
        database, source_event_id=event_id, attempt_id=attempt
    )
    assert authorised is True and request.dispatch_attempt_id == attempt


def test_start_whose_answer_was_lost_is_recovered_only_by_the_same_attempt(
    database: Database,
) -> None:
    context = Context(database)
    event_id, attempt = _red(context), uuid.uuid4()

    # The start committed, but the client was told the outcome is unknown: it
    # holds no authorisation and has not called the driver.
    with pytest.raises(DatabaseCommitOutcomeUnknownError):
        reject_dispatch.start_dispatch(
            _AnswerLost(database),  # type: ignore[arg-type]
            source_event_id=event_id,
            attempt_id=attempt,
        )

    repeated = reject_dispatch.start_dispatch(database, source_event_id=event_id, attempt_id=attempt)
    assert repeated[1] is True
    assert repeated[0].state is RejectState.DISPATCHING


def test_requests_left_pending_or_dispatching_stay_as_warnings_and_are_never_moved(
    database: Database,
) -> None:
    # A client that crashed before starting, and one that crashed mid-attempt.
    assert TEST_DATABASE_URL is not None
    context = Context(database)
    never_started = _red(context, "SYN-NEVER-STARTED")
    crashed_mid_attempt = _red(context, "SYN-CRASHED")
    done = _red(context, "SYN-DONE")
    attempt = uuid.uuid4()
    reject_dispatch.start_dispatch(
        database, source_event_id=crashed_mid_attempt, attempt_id=uuid.uuid4()
    )
    reject_dispatch.start_dispatch(database, source_event_id=done, attempt_id=attempt)
    reject_dispatch.record_dispatch_result(
        database, source_event_id=done, attempt_id=attempt, outcome=RejectState.DISPATCHED
    )
    before = _rows(database, "reject_requests", "source_event_id")

    # A restart, replays of the original events, new scans, History switches and
    # reads: nothing in the backend dispatches, resends, expires or resolves.
    restarted = Database(TEST_DATABASE_URL)
    try:
        warnings = reject_dispatch.list_warnings(restarted)
        scan_events.get_scan_event(restarted, never_started)
        _scan(context, "SYN-OTHER")
        history_setting.set_history_setting(restarted, enabled=False)
        history_setting.set_history_setting(restarted, enabled=True)
        warnings_again = reject_dispatch.list_warnings(restarted)
    finally:
        restarted.dispose()

    # Newest first; the DISPATCHED request is not a warning.
    assert [(w.source_event_id, w.state, w.warning) for w in warnings.items] == [
        (crashed_mid_attempt, RejectState.DISPATCHING, "OUTCOME_UNCERTAIN"),
        (never_started, RejectState.PENDING, "NOT_DISPATCHED"),
    ]
    assert (warnings.total_count, warnings.has_more) == (2, False)
    assert warnings_again == warnings
    assert _rows(database, "reject_requests", "source_event_id") == before


def test_replay_shows_the_current_dispatch_state_and_the_original_decision(
    database: Database,
) -> None:
    context = Context(database)
    event = _event(context, "SYN-REPLAY-STATE", score="1")
    original = scan_events.process_scan_event(database, event)
    attempt = uuid.uuid4()
    reject_dispatch.start_dispatch(
        database, source_event_id=original.source_event_id, attempt_id=attempt
    )
    reject_dispatch.record_dispatch_result(
        database,
        source_event_id=original.source_event_id,
        attempt_id=attempt,
        outcome=RejectState.DISPATCHED,
    )

    replay = scan_events.process_scan_event(database, event)

    assert (replay.result, replay.reasons) == (original.result, original.reasons)
    assert replay.reject_request is not None
    # A delayed replay sees that the request was already handled: nothing to do.
    assert replay.reject_request.state is RejectState.DISPATCHED
    assert _count(database, "reject_requests") == 1


def test_dispatch_changes_only_the_dispatch_columns(database: Database) -> None:
    context = Context(database)
    event_id, attempt = _red(context), uuid.uuid4()
    before = _snapshot(database)

    reject_dispatch.start_dispatch(database, source_event_id=event_id, attempt_id=attempt)
    reject_dispatch.record_dispatch_result(
        database, source_event_id=event_id, attempt_id=attempt, outcome=RejectState.DISPATCH_FAILED
    )

    after = _snapshot(database)
    for table in ("global_barcodes", "event_receipts", "scan_decisions", "scan_history"):
        assert after[table] == before[table]
    with database.session() as session:
        row = session.execute(text("SELECT * FROM reject_requests")).mappings().one()
    # Key, Barcode and creation time are untouched.
    assert (row["source_event_id"], row["barcode"]) == (event_id, "SYN-RED")
    assert row["created_at"] == before["reject_requests"][0][-1]


# --- Reject warnings: paging --------------------------------------------------

SEED_BASE = datetime(2026, 3, 1, 12, 0, 0, tzinfo=UTC)

_SEED_STATE_COLUMNS = {
    # state: (has an attempt, has a result)
    "PENDING": (False, False),
    "DISPATCHING": (True, False),
    "DISPATCHED": (True, True),
    "DISPATCH_FAILED": (True, True),
    "UNCERTAIN": (True, True),
}


def _seed_requests(
    context: Context,
    count: int,
    *,
    state: str = "PENDING",
    base: datetime = SEED_BASE,
    same_time: bool = False,
) -> list[uuid.UUID]:
    """Stores `count` synthetic RED events with a Reject Request each, in one statement.

    Creation times are `base` plus one millisecond per request, or all exactly
    `base`. Returned oldest first (in ID order when the times are equal).
    """
    started, finished = _SEED_STATE_COLUMNS[state]
    with context.database.transaction() as session:
        rows = session.execute(
            text(
                "WITH ids AS MATERIALIZED ("
                "  SELECT gen_random_uuid() AS id, n FROM generate_series(1, :count) AS n),"
                " receipts AS ("
                "  INSERT INTO event_receipts (source_event_id, fingerprint_version, fingerprint,"
                "   product_id, profile_version_id, barcode_claim)"
                "  SELECT id, 2, repeat('0', 64), :product,"
                "   (SELECT id FROM barcode_profile_versions WHERE product_id = :product LIMIT 1),"
                "   'FIRST_OCCURRENCE' FROM ids),"
                " decisions AS ("
                "  INSERT INTO scan_decisions (source_event_id, result, is_duplicate,"
                "   is_low_score, is_count_too_short, history_recorded)"
                "  SELECT id, 'RED', false, true, false, false FROM ids)"
                " INSERT INTO reject_requests (source_event_id, barcode, state,"
                "  dispatch_attempt_id, dispatch_started_at, dispatch_result_at, created_at)"
                " SELECT id, 'SYN-SEED-' || n, :state,"
                "  CASE WHEN :started THEN gen_random_uuid() END,"
                "  CASE WHEN :started THEN CAST(:base AS timestamptz) END,"
                "  CASE WHEN :finished THEN CAST(:base AS timestamptz) END,"
                "  CAST(:base AS timestamptz)"
                "   + CASE WHEN :same_time THEN interval '0' ELSE n * interval '1 millisecond' END"
                " FROM ids RETURNING source_event_id, created_at"
            ),
            {
                "count": count,
                "product": context.product_id,
                "state": state,
                "started": started,
                "finished": finished,
                "base": base,
                "same_time": same_time,
            },
        ).all()
    return [row.source_event_id for row in sorted(rows, key=lambda r: (r.created_at, r.source_event_id))]


def _all_pages(database: Database, limit: int) -> list[reject_dispatch.WarningsPage]:
    pages = [reject_dispatch.list_warnings(database, limit=limit)]
    while pages[-1].has_more:
        assert len(pages) < 1000
        pages.append(
            reject_dispatch.list_warnings(database, limit=limit, cursor=pages[-1].next_cursor)
        )
    return pages


def _ids(pages: list[reject_dispatch.WarningsPage]) -> list[uuid.UUID]:
    return [item.source_event_id for page in pages for item in page.items]


def test_no_warnings_is_an_empty_last_page(database: Database) -> None:
    context = Context(database)
    _seed_requests(context, 3, state="DISPATCHED")

    page = reject_dispatch.list_warnings(database)

    assert page == reject_dispatch.WarningsPage(
        items=(), total_count=0, has_more=False, next_cursor=None
    )


def test_exactly_200_warnings_fit_one_full_page_with_nothing_more(database: Database) -> None:
    context = Context(database)
    seeded = _seed_requests(context, 200)

    page = reject_dispatch.list_warnings(database, limit=200)

    assert len(page.items) == 200
    assert (page.total_count, page.has_more, page.next_cursor) == (200, False, None)
    assert [item.source_event_id for item in page.items] == seeded[::-1]


def test_more_than_200_warnings_are_all_retrievable_and_never_silently_cut(
    database: Database,
) -> None:
    # The reviewed defect: 200 rows were returned with no sign that more existed.
    context = Context(database)
    seeded = _seed_requests(context, 201)

    first = reject_dispatch.list_warnings(database, limit=200)
    second = reject_dispatch.list_warnings(database, limit=200, cursor=first.next_cursor)

    assert len(first.items) == 200
    # The page itself says it is not everything.
    assert (first.total_count, first.has_more) == (201, True)
    assert first.next_cursor is not None
    assert [item.source_event_id for item in second.items] == [seeded[0]]
    assert (second.total_count, second.has_more, second.next_cursor) == (201, False, None)


@pytest.mark.parametrize("limit", [1, 7, 50, 200])
def test_following_the_cursors_reaches_every_warning_exactly_once_newest_first(
    database: Database, limit: int
) -> None:
    context = Context(database)
    seeded = _seed_requests(context, 23 if limit == 1 else 450)

    pages = _all_pages(database, limit)

    assert _ids(pages) == seeded[::-1]
    assert [len(page.items) for page in pages[:-1]] == [limit] * (len(pages) - 1)
    assert all(page.total_count == len(seeded) for page in pages)
    assert [page.has_more for page in pages] == [True] * (len(pages) - 1) + [False]
    assert all((page.next_cursor is not None) == page.has_more for page in pages)
    assert len(pages) == -(-len(seeded) // limit)


def test_default_page_is_bounded_and_says_more_exist(database: Database) -> None:
    context = Context(database)
    _seed_requests(context, 260)

    page = reject_dispatch.list_warnings(database)

    assert len(page.items) == 50
    assert (page.total_count, page.has_more) == (260, True)


def test_newer_failed_and_uncertain_requests_are_on_the_first_page(database: Database) -> None:
    # 300 old requests that were never dispatched must not hide what just went wrong.
    context = Context(database)
    _seed_requests(context, 300)
    later = SEED_BASE + timedelta(hours=1)
    failed = _seed_requests(context, 1, state="DISPATCH_FAILED", base=later)[0]
    uncertain = _seed_requests(context, 1, state="UNCERTAIN", base=later + timedelta(seconds=1))[0]
    crashed = _seed_requests(context, 1, state="DISPATCHING", base=later + timedelta(seconds=2))[0]

    page = reject_dispatch.list_warnings(database, limit=10)

    assert [(item.source_event_id, item.warning) for item in page.items[:3]] == [
        (crashed, "OUTCOME_UNCERTAIN"),
        (uncertain, "OUTCOME_UNCERTAIN"),
        (failed, "DISPATCH_FAILED"),
    ]
    assert all(item.warning == "NOT_DISPATCHED" for item in page.items[3:])
    assert (page.total_count, page.has_more) == (303, True)


def test_dispatched_requests_are_excluded_from_items_and_from_the_count(
    database: Database,
) -> None:
    context = Context(database)
    dispatched = _seed_requests(context, 120, state="DISPATCHED")
    warnings = (
        _seed_requests(context, 30, base=SEED_BASE + timedelta(minutes=1))
        + _seed_requests(context, 30, state="UNCERTAIN", base=SEED_BASE + timedelta(minutes=2))
        + _seed_requests(context, 30, state="DISPATCH_FAILED", base=SEED_BASE + timedelta(minutes=3))
        + _seed_requests(context, 30, state="DISPATCHING", base=SEED_BASE + timedelta(minutes=4))
    )

    pages = _all_pages(database, 50)

    assert _ids(pages) == warnings[::-1]
    assert not set(_ids(pages)) & set(dispatched)
    assert all(page.total_count == 120 for page in pages)
    # The classifications are the existing ones.
    assert {item.state.value: item.warning for page in pages for item in page.items} == {
        "PENDING": "NOT_DISPATCHED",
        "UNCERTAIN": "OUTCOME_UNCERTAIN",
        "DISPATCH_FAILED": "DISPATCH_FAILED",
        "DISPATCHING": "OUTCOME_UNCERTAIN",
    }


def test_order_is_total_and_paging_is_stable_when_creation_times_are_equal(
    database: Database,
) -> None:
    context = Context(database)
    seeded = _seed_requests(context, 130, same_time=True)
    with database.session() as session:
        distinct_times = session.execute(
            text("SELECT count(DISTINCT created_at) FROM reject_requests")
        ).scalar_one()
    assert distinct_times == 1

    pages = _all_pages(database, 25)
    again = _all_pages(database, 25)

    # The event ID breaks the tie: descending, no row twice, none missing.
    assert _ids(pages) == sorted(seeded, key=lambda value: value.int, reverse=True)
    assert len(set(_ids(pages))) == 130
    assert _ids(again) == _ids(pages)
    assert [page.next_cursor for page in again] == [page.next_cursor for page in pages]


def test_changes_between_page_reads_cause_no_duplicate_and_hide_no_remaining_warning(
    database: Database,
) -> None:
    context = Context(database)
    seeded = _seed_requests(context, 60)  # oldest first
    newest_first = seeded[::-1]

    first = reject_dispatch.list_warnings(database, limit=20)
    # Between the two reads: one already-read request and one not-yet-read
    # request are dispatched, and a new warning appears.
    resolved_read, resolved_unread = newest_first[5], newest_first[30]
    with database.transaction() as session:
        session.execute(
            text(
                "UPDATE reject_requests SET state = 'DISPATCHED',"
                " dispatch_attempt_id = gen_random_uuid(), dispatch_started_at = now(),"
                " dispatch_result_at = now() WHERE source_event_id = ANY(:ids)"
            ),
            {"ids": [resolved_read, resolved_unread]},
        )
    arrived = _seed_requests(context, 1, state="UNCERTAIN", base=SEED_BASE + timedelta(days=1))[0]
    rest = [first]
    while rest[-1].has_more:
        rest.append(reject_dispatch.list_warnings(database, limit=20, cursor=rest[-1].next_cursor))

    walked = _ids(rest)
    assert len(walked) == len(set(walked))
    # Every request that is still a warning and older than the first page's end is there.
    assert walked == [i for i in newest_first if i != resolved_unread]
    # The count is taken at each read: 60, then 60 - 2 + 1.
    assert [page.total_count for page in rest] == [60, 59, 59]
    # The newcomer is newer than every cursor: seen by starting again, and first.
    assert arrived not in walked
    restarted = _all_pages(database, 20)
    assert _ids(restarted)[0] == arrived
    assert set(_ids(restarted)) == (set(seeded) | {arrived}) - {resolved_read, resolved_unread}
    assert restarted[0].total_count == 59


def test_cursor_of_a_request_that_was_since_dispatched_still_works(database: Database) -> None:
    context = Context(database)
    seeded = _seed_requests(context, 30)
    first = reject_dispatch.list_warnings(database, limit=10)
    last_of_first = first.items[-1].source_event_id
    with database.transaction() as session:
        session.execute(
            text(
                "UPDATE reject_requests SET state = 'DISPATCHED',"
                " dispatch_attempt_id = gen_random_uuid(), dispatch_started_at = now(),"
                " dispatch_result_at = now() WHERE source_event_id = :id"
            ),
            {"id": last_of_first},
        )

    second = reject_dispatch.list_warnings(database, limit=10, cursor=first.next_cursor)

    # The cursor is a position, not a row: the page continues right after it.
    assert [item.source_event_id for item in second.items] == seeded[::-1][10:20]


def test_a_page_reads_only_its_own_rows_from_the_database(database: Database) -> None:
    from sqlalchemy import event as sqlalchemy_event

    context = Context(database)
    _seed_requests(context, 400)
    fetched: list[int] = []

    def count_rows(conn, cursor, statement, parameters, context_, executemany):  # type: ignore[no-untyped-def]
        if "FROM reject_requests JOIN scan_decisions" in statement:
            fetched.append(cursor.rowcount)

    sqlalchemy_event.listen(database.engine, "after_cursor_execute", count_rows)
    try:
        page = reject_dispatch.list_warnings(database, limit=25)
    finally:
        sqlalchemy_event.remove(database.engine, "after_cursor_execute", count_rows)

    # The requested page plus the one row that answers "is there more", out of 400.
    assert fetched == [26]
    assert (len(page.items), page.total_count) == (25, 400)


@pytest.mark.parametrize("limit", [0, -1, 201, 10_000, True, "50", 1.5, None])
def test_invalid_page_size_is_refused(database: Database, limit: object) -> None:
    with pytest.raises(reject_dispatch.InvalidWarningsPageError) as excinfo:
        reject_dispatch.list_warnings(database, limit=limit)  # type: ignore[arg-type]

    assert excinfo.value.field == "limit"
    assert database.engine.pool.checkedout() == 0


def test_invalid_cursor_is_refused_and_never_quoted(database: Database) -> None:
    context = Context(database)
    _seed_requests(context, 5)
    valid = reject_dispatch.list_warnings(database, limit=2).next_cursor
    assert valid is not None
    naive = reject_dispatch._encode_cursor(datetime(2026, 1, 2, 3, 4, 5), uuid.uuid4())

    for cursor in (
        "SYNTHETIC_CURSOR_VALUE",
        "",
        "====",
        valid[:-4],
        valid + "AAAA",
        valid.lower(),
        naive,
        "é",
    ):
        with pytest.raises(reject_dispatch.InvalidWarningsPageError) as excinfo:
            reject_dispatch.list_warnings(database, cursor=cursor)
        assert excinfo.value.field == "cursor"
        assert "SYNTHETIC" not in str(excinfo.value)


def _state_rows(database: Database) -> list[tuple[object, ...]]:
    with database.session() as session:
        return [
            tuple(row)
            for row in session.execute(
                text(
                    "SELECT source_event_id, state, dispatch_attempt_id, dispatch_started_at,"
                    " dispatch_result_at, created_at FROM reject_requests ORDER BY source_event_id"
                )
            )
        ]


def _refused(database: Database, cursor: str) -> None:
    with pytest.raises(reject_dispatch.InvalidWarningsPageError) as excinfo:
        reject_dispatch.list_warnings(database, limit=10, cursor=cursor)
    assert (excinfo.value.field, excinfo.value.message) == ("cursor", "is not a valid cursor")
    assert database.engine.pool.checkedout() == 0


def test_server_issued_cursor_is_accepted_and_continues_right_after_its_anchor(
    database: Database,
) -> None:
    context = Context(database)
    seeded = _seed_requests(context, 30)

    first = reject_dispatch.list_warnings(database, limit=10)
    assert first.next_cursor is not None
    anchor_time, anchor_id = reject_dispatch._decode_cursor(first.next_cursor)
    second = reject_dispatch.list_warnings(database, limit=10, cursor=first.next_cursor)

    assert anchor_id == first.items[-1].source_event_id
    assert anchor_time == first.items[-1].created_at
    assert [item.source_event_id for item in second.items] == seeded[::-1][10:20]
    assert (second.total_count, second.has_more) == (30, True)


def test_cursor_naming_a_nonexistent_request_is_refused_and_skips_nothing(
    database: Database,
) -> None:
    # The reviewed defect: a well-formed, made-up position was read from, so
    # every warning newer than it was silently left out.
    context = Context(database)
    _seed_requests(context, 30)
    real = reject_dispatch.list_warnings(database, limit=10)
    real_time = real.items[-1].created_at

    for created_at in (
        real_time,  # a real time, an unknown ID
        SEED_BASE - timedelta(days=365),  # before every warning
        SEED_BASE + timedelta(days=365),  # after every warning
    ):
        _refused(database, reject_dispatch._encode_cursor(created_at, uuid.uuid4()))


def test_cursor_pairing_an_existing_request_with_another_time_is_refused(
    database: Database,
) -> None:
    context = Context(database)
    _seed_requests(context, 30)
    page = reject_dispatch.list_warnings(database, limit=10)
    anchor = page.items[-1]

    for created_at in (
        anchor.created_at + timedelta(microseconds=1),
        anchor.created_at - timedelta(microseconds=1),
        page.items[0].created_at,  # the stored time of a different request
        anchor.created_at - timedelta(days=365),
    ):
        _refused(database, reject_dispatch._encode_cursor(created_at, anchor.source_event_id))


def test_cursor_stating_the_stored_instant_in_another_offset_reads_the_same_page(
    database: Database,
) -> None:
    # The position used is the stored one, whatever offset the text was written in.
    context = Context(database)
    _seed_requests(context, 30)
    first = reject_dispatch.list_warnings(database, limit=10)
    anchor = first.items[-1]
    shifted = anchor.created_at.astimezone(timezone(timedelta(hours=5, minutes=30)))

    same = reject_dispatch.list_warnings(
        database, limit=10, cursor=reject_dispatch._encode_cursor(shifted, anchor.source_event_id)
    )

    assert same == reject_dispatch.list_warnings(database, limit=10, cursor=first.next_cursor)


def test_cursor_whose_anchor_became_dispatched_stays_valid_through_the_whole_walk(
    database: Database,
) -> None:
    context = Context(database)
    seeded = _seed_requests(context, 230)
    newest_first = seeded[::-1]
    first = reject_dispatch.list_warnings(database, limit=100)
    anchor = first.items[-1].source_event_id
    with database.transaction() as session:
        session.execute(
            text(
                "UPDATE reject_requests SET state = 'DISPATCHED',"
                " dispatch_attempt_id = gen_random_uuid(), dispatch_started_at = now(),"
                " dispatch_result_at = now() WHERE source_event_id = :id"
            ),
            {"id": anchor},
        )

    pages = [first]
    while pages[-1].has_more:
        pages.append(
            reject_dispatch.list_warnings(database, limit=100, cursor=pages[-1].next_cursor)
        )

    # The anchor is no longer a warning; it is still a position.
    assert _ids(pages) == newest_first
    assert [page.total_count for page in pages] == [230, 229, 229]
    assert [page.has_more for page in pages] == [True, True, False]
    assert pages[-1].next_cursor is None


def test_equal_creation_times_accept_only_cursors_naming_stored_requests(
    database: Database,
) -> None:
    context = Context(database)
    seeded = _seed_requests(context, 60, same_time=True)
    by_id = sorted(seeded, key=lambda value: value.int, reverse=True)
    first = reject_dispatch.list_warnings(database, limit=25)
    shared_time = first.items[0].created_at

    # Any stored request is a position, also one that was not the end of a page.
    middle = reject_dispatch.list_warnings(
        database, limit=25, cursor=reject_dispatch._encode_cursor(shared_time, by_id[9])
    )

    assert [item.source_event_id for item in middle.items] == by_id[10:35]
    assert _ids(_all_pages(database, 25)) == by_id
    # The shared time with an ID that is not stored is not a position.
    _refused(database, reject_dispatch._encode_cursor(shared_time, uuid.uuid4()))


def test_empty_backlog_has_no_position_to_name(database: Database) -> None:
    Context(database)

    page = reject_dispatch.list_warnings(database)

    assert page == reject_dispatch.WarningsPage(
        items=(), total_count=0, has_more=False, next_cursor=None
    )
    _refused(database, reject_dispatch._encode_cursor(SEED_BASE, uuid.uuid4()))


def test_reading_warnings_with_any_cursor_changes_no_request(database: Database) -> None:
    context = Context(database)
    _seed_requests(context, 215)
    for offset, state in enumerate(("DISPATCHING", "UNCERTAIN", "DISPATCH_FAILED", "DISPATCHED")):
        _seed_requests(context, 3, state=state, base=SEED_BASE + timedelta(minutes=offset + 1))
    before = _state_rows(database)
    counts = {
        table: _count(database, table)
        for table in ("event_receipts", "scan_decisions", "scan_history", "global_barcodes")
    }

    pages = _all_pages(database, 200)
    anchor = pages[0].items[-1]
    _refused(database, reject_dispatch._encode_cursor(anchor.created_at, uuid.uuid4()))
    _refused(
        database,
        reject_dispatch._encode_cursor(
            anchor.created_at + timedelta(seconds=1), anchor.source_event_id
        ),
    )
    with pytest.raises(reject_dispatch.InvalidWarningsPageError):
        reject_dispatch.list_warnings(database, cursor="not-a-cursor")

    assert len(_ids(pages)) == 224
    assert _state_rows(database) == before
    assert counts == {table: _count(database, table) for table in counts}


def test_http_fabricated_and_malformed_cursors_are_422_and_real_ones_are_200(
    api: TestClient, database: Database
) -> None:
    context = Context(database)
    seeded = _seed_requests(context, 205)
    warnings = f"{FAKE}/reject-requests/warnings"
    before = _state_rows(database)
    first = api.get(warnings, params={"limit": 200})
    anchor = first.json()["items"][-1]
    anchor_time = datetime.fromisoformat(anchor["created_at"])
    anchor_id = uuid.UUID(anchor["source_event_id"])

    issued = api.get(warnings, params={"limit": 200, "cursor": first.json()["next_cursor"]})
    refused = [
        api.get(warnings, params={"cursor": cursor})
        for cursor in (
            reject_dispatch._encode_cursor(anchor_time, uuid.uuid4()),
            reject_dispatch._encode_cursor(anchor_time + timedelta(microseconds=1), anchor_id),
            reject_dispatch._encode_cursor(SEED_BASE - timedelta(days=1), uuid.uuid4()),
            "not-a-cursor",
            "bm9uc2Vuc2U=",
            first.json()["next_cursor"][:-4],
        )
    ]
    with database.transaction() as session:
        session.execute(
            text(
                "UPDATE reject_requests SET state = 'DISPATCHED',"
                " dispatch_attempt_id = gen_random_uuid(), dispatch_started_at = now(),"
                " dispatch_result_at = now() WHERE source_event_id = :id"
            ),
            {"id": anchor_id},
        )
    after_dispatch = api.get(
        warnings, params={"limit": 200, "cursor": first.json()["next_cursor"]}
    )

    assert (first.status_code, issued.status_code, after_dispatch.status_code) == (200, 200, 200)
    assert [item["source_event_id"] for item in issued.json()["items"]] == [
        str(value) for value in seeded[::-1][200:]
    ]
    assert (issued.json()["total_count"], issued.json()["has_more"]) == (205, False)
    assert issued.json()["next_cursor"] is None
    assert after_dispatch.json()["items"] == issued.json()["items"]
    assert after_dispatch.json()["total_count"] == 204
    assert [response.status_code for response in refused] == [422] * 6
    assert all(
        response.json()["details"]
        == [{"field": "query.cursor", "message": "is not a valid cursor"}]
        for response in refused
    )
    # Only the explicit UPDATE above changed anything.
    assert [row for row in _state_rows(database) if row[0] != anchor_id] == [
        row for row in before if row[0] != anchor_id
    ]


def test_listing_warnings_changes_nothing(database: Database) -> None:
    # No expiry, no automatic dispatch, no resolution: reading is only reading.
    context = Context(database)
    _seed_requests(context, 40)
    _seed_requests(context, 5, state="DISPATCHING", base=SEED_BASE + timedelta(minutes=1))
    before = _rows(database, "reject_requests", "source_event_id")

    _all_pages(database, 7)
    _all_pages(database, 200)

    assert _rows(database, "reject_requests", "source_event_id") == before


# --- over HTTP ---------------------------------------------------------------


@pytest.fixture
def api(database: Database, make_app: Callable[..., FastAPI]) -> Iterator[TestClient]:
    app = make_app(database_url=TEST_DATABASE_URL, internal_fake_scan_enabled=True)
    with loopback_client(app) as client:
        yield client


def _body(context: Context, barcode: str, **changes: object) -> dict[str, object]:
    body: dict[str, object] = {
        "source_event_id": str(uuid.uuid4()),
        "product_id": str(context.product_id),
        "batch_id": str(context.batch_id),
        "barcode": barcode,
        "camera_score": 90,
        "camera_count": 12,
        "captured_at": "2026-01-02T03:04:05.123456Z",
    }
    body.update(changes)
    return body


def test_http_full_backend_flow(api: TestClient, database: Database) -> None:
    context = Context(database)
    first_body = _body(context, "SYN-HTTP-1", camera_score=50, camera_count=12)
    red_body = _body(context, "SYN-HTTP-1", camera_score=49.5, camera_count=3)

    first = api.post(EVENTS, json=first_body)
    red = api.post(EVENTS, json=red_body)
    replay = api.post(EVENTS, json=red_body)
    conflict = api.post(EVENTS, json={**red_body, "camera_count": 12})
    empty = api.post(EVENTS, json=_body(context, "", camera_score=0, camera_count=0))
    fetched = api.get(f"{EVENTS}/{red_body['source_event_id']}")

    assert (first.status_code, first.json()["result"], first.json()["reasons"]) == (201, "PASS", [])
    assert first.json()["reject_request"] is None
    assert red.status_code == 201
    assert red.json()["result"] == "RED"
    assert red.json()["reasons"] == ["DUPLICATE", "LOW_SCORE", "COUNT_TOO_SHORT"]
    assert (red.json()["min_camera_score"], red.json()["expected_camera_count"]) == ("50", 12)
    assert red.json()["reject_request"]["state"] == "PENDING"
    assert red.json()["reject_request"]["barcode"] == "SYN-HTTP-1"
    assert replay.status_code == 200
    assert replay.json() == fetched.json() == {**red.json(), "replayed": True}
    assert conflict.status_code == 409
    assert conflict.json()["error_code"] == "idempotency_conflict"
    assert empty.json()["result"] == "NO_READ"
    assert (empty.json()["reject_request"]["barcode"], empty.json()["reject_request"]["reasons"]) == ("", [])
    assert empty.json()["reject_request"]["state"] == "PENDING"

    reject = f"{FAKE}/reject-requests/{red_body['source_event_id']}"
    attempt = str(uuid.uuid4())
    warnings_before = api.get(f"{FAKE}/reject-requests/warnings").json()
    started = api.post(f"{reject}/dispatch-start", json={"attempt_id": attempt})
    started_again = api.post(f"{reject}/dispatch-start", json={"attempt_id": attempt})
    other_attempt = api.post(f"{reject}/dispatch-start", json={"attempt_id": str(uuid.uuid4())})
    wrong_attempt = api.post(
        f"{reject}/dispatch-result", json={"attempt_id": str(uuid.uuid4()), "outcome": "DISPATCHED"}
    )
    finished = api.post(
        f"{reject}/dispatch-result", json={"attempt_id": attempt, "outcome": "DISPATCHED"}
    )
    changed = api.post(
        f"{reject}/dispatch-result", json={"attempt_id": attempt, "outcome": "UNCERTAIN"}
    )
    after_finish = api.post(f"{reject}/dispatch-start", json={"attempt_id": attempt})

    # The RED's and the NO_READ's Reject Requests.
    assert [w["warning"] for w in warnings_before["items"]] == ["NOT_DISPATCHED", "NOT_DISPATCHED"]
    assert (warnings_before["total_count"], warnings_before["has_more"]) == (2, False)
    assert (started.json()["authorised"], started_again.json()["authorised"]) == (True, True)
    assert other_attempt.json()["authorised"] is False
    assert wrong_attempt.json()["error_code"] == "dispatch_attempt_mismatch"
    assert (finished.status_code, finished.json()["state"]) == (200, "DISPATCHED")
    assert changed.json()["error_code"] == "dispatch_result_conflict"
    assert after_finish.json()["authorised"] is False
    assert api.get(reject).json() == finished.json()
    warnings_after = api.get(f"{FAKE}/reject-requests/warnings").json()
    # Only the NO_READ's request is left: nobody dispatched it in this test.
    assert [w["source_event_id"] for w in warnings_after["items"]] == [empty.json()["source_event_id"]]
    assert (warnings_after["total_count"], warnings_after["has_more"]) == (1, False)
    assert api.get(f"{FAKE}/reject-requests/{first_body['source_event_id']}").status_code == 404
    not_started = api.post(
        f"{FAKE}/reject-requests/{uuid.uuid4()}/dispatch-result",
        json={"attempt_id": attempt, "outcome": "DISPATCHED"},
    )
    assert not_started.status_code == 404


def test_http_history_setting_and_refusals(api: TestClient, database: Database) -> None:
    context = Context(database)
    without_profile = configuration.create_product(
        database, factory_id=context.factory_id, code="P-none", name="Synthetic, no profile"
    ).id

    assert api.get(f"{FAKE}/history-setting").json() == {"enabled": True, "changed_at": None}
    off = api.put(f"{FAKE}/history-setting", json={"enabled": False})
    while_off = api.post(EVENTS, json=_body(context, "SYN-HTTP-OFF", camera_score=1))
    off_again = api.put(f"{FAKE}/history-setting", json={"enabled": False})
    on = api.put(f"{FAKE}/history-setting", json={"enabled": True})
    while_on = api.post(EVENTS, json=_body(context, "SYN-HTTP-OFF"))
    refusals = [
        api.post(EVENTS, json=_body(context, "SYN-N", product_id=str(without_profile))),
        api.post(EVENTS, json=_body(context, "SYN-N", product_id=str(uuid.uuid4()))),
        api.post(EVENTS, json=_body(context, "SYN-N", batch_id=str(uuid.uuid4()))),
        api.post(EVENTS, json=_body(context, "  ")),
        api.get(f"{EVENTS}/{uuid.uuid4()}"),
    ]

    assert off.json()["enabled"] is False and off.json()["changed_at"] is not None
    assert off_again.json() == off.json()
    assert on.json()["enabled"] is True
    assert while_off.json()["history_recorded"] is False
    assert while_off.json()["reject_request"]["barcode"] == "SYN-HTTP-OFF"
    assert (while_on.json()["history_recorded"], while_on.json()["reasons"]) == (True, ["DUPLICATE"])
    assert [r.status_code for r in refusals] == [409, 404, 404, 422, 404]
    assert refusals[0].json()["error_code"] == "product_context_not_usable"
    assert all("result" not in r.json() for r in refusals)
    assert _count(database, "history_setting_changes") == 2
    assert _count(database, "scan_history") == 1


def test_http_concurrent_scans_and_starts(api: TestClient, database: Database) -> None:
    context = Context(database)
    bodies = [_body(context, "SYN-HTTP-RACE") for _ in range(6)]

    with ThreadPoolExecutor(max_workers=6) as pool:
        responses = list(pool.map(lambda body: api.post(EVENTS, json=body), bodies))
    red = next(r.json() for r in responses if r.json()["result"] == "RED")
    start = f"{FAKE}/reject-requests/{red['source_event_id']}/dispatch-start"
    with ThreadPoolExecutor(max_workers=6) as pool:
        starts = list(
            pool.map(lambda _: api.post(start, json={"attempt_id": str(uuid.uuid4())}), range(6))
        )

    assert [r.status_code for r in responses] == [201] * 6
    assert sorted(r.json()["result"] for r in responses) == ["PASS"] + ["RED"] * 5
    assert [s.status_code for s in starts] == [200] * 6
    assert sum(s.json()["authorised"] for s in starts) == 1
    assert _count(database, "reject_requests") == 5


def test_http_warnings_are_paged_newest_first_with_a_count(
    api: TestClient, database: Database
) -> None:
    context = Context(database)
    seeded = _seed_requests(context, 205)
    failed = _seed_requests(
        context, 1, state="DISPATCH_FAILED", base=SEED_BASE + timedelta(hours=1)
    )[0]
    warnings = f"{FAKE}/reject-requests/warnings"

    default = api.get(warnings)
    pages = [api.get(f"{warnings}?limit=100")]
    while pages[-1].json()["has_more"]:
        assert len(pages) < 10
        pages.append(api.get(warnings, params={"limit": 100, "cursor": pages[-1].json()["next_cursor"]}))
    invalid = [
        api.get(f"{warnings}?limit=0"),
        api.get(f"{warnings}?limit=201"),
        api.get(f"{warnings}?cursor=not-a-cursor"),
    ]

    assert default.status_code == 200
    assert len(default.json()["items"]) == 50
    assert (default.json()["total_count"], default.json()["has_more"]) == (206, True)
    assert default.json()["items"][0]["source_event_id"] == str(failed)
    assert default.json()["items"][0]["warning"] == "DISPATCH_FAILED"
    assert [len(page.json()["items"]) for page in pages] == [100, 100, 6]
    assert [page.json()["total_count"] for page in pages] == [206] * 3
    assert pages[-1].json()["next_cursor"] is None
    walked = [item["source_event_id"] for page in pages for item in page.json()["items"]]
    assert walked == [str(failed)] + [str(value) for value in seeded[::-1]]
    assert [response.status_code for response in invalid] == [422, 422, 422]
    assert invalid[2].json()["details"] == [
        {"field": "query.cursor", "message": "is not a valid cursor"}
    ]


def test_http_phase_1_1d_endpoint_is_unchanged(api: TestClient, database: Database) -> None:
    context = Context(database)
    body = _body(context, "SYN-OBSERVED")
    del body["captured_at"]

    observed = api.post(f"{FAKE}/scan-observations", json=body)
    replay = api.post(f"{FAKE}/scan-observations", json=body)

    assert (observed.status_code, replay.status_code) == (201, 200)
    assert set(observed.json()) == {
        "source_event_id",
        "barcode_claim",
        "product_id",
        "profile_version_id",
        "batch_id",
        "recorded_at",
        "replayed",
    }
    # Observation only: no decision, no Reject Request, no History.
    assert _counts(database) == {
        "global_barcodes": 1,
        "event_receipts": 1,
        "scan_decisions": 0,
        "reject_requests": 0,
        "scan_history": 0,
    }
