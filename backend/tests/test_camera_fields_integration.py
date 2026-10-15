"""Extra Camera fields, parser issues and the Batch field catalogue in PostgreSQL (Phase 1.1G-M1).

Skipped unless STV2_TEST_DATABASE_URL is set. Reached only through the guarded
fixtures of tests/conftest.py (the dedicated local test database, migrated once
for this module, emptied after each test, removed at the end). Synthetic data
only. Concurrency is made deterministic by holding one transaction open while a
second one is shown to wait, not by timing alone.
"""

import threading
import uuid
from collections.abc import Callable, Iterator
from concurrent.futures import ThreadPoolExecutor
from datetime import UTC, datetime
from decimal import Decimal

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient
from sqlalchemy import text
from sqlalchemy.exc import IntegrityError

from app.application import batches, history_setting, scan_events
from app.application import product_configuration as configuration
from app.application.scan_observations import IdempotencyConflictError
from app.domain.camera_fields import MAX_CATALOGUE_ENTRIES
from app.domain.scan_event import RedReason, RejectState, ScanEvent, ScanResult
from app.infrastructure.database import Database, DatabaseCommitOutcomeUnknownError
from tests.conftest import loopback_client
from tests.database_support import TEST_DATABASE_URL

pytestmark = pytest.mark.skipif(
    not TEST_DATABASE_URL,
    reason="PostgreSQL integration not verified: STV2_TEST_DATABASE_URL is not set",
)

CAPTURED = datetime(2026, 1, 2, 3, 4, 5, 123456, tzinfo=UTC)
FIELDS = [
    {"position": 4, "name": "SAP", "value": "00114503"},
    {"position": 6, "name": "Model", "value": "100 Plus"},
]
ISSUES = [
    {"position": 5, "name": "Batch", "code": "DUPLICATE_NAME"},
    {"position": 7, "name": "batch", "code": "DUPLICATE_NAME"},
    {"position": 8, "name": None, "code": "SEGMENT_WITHOUT_SEPARATOR"},
    {"position": 9, "name": "Note", "code": "VALUE_INVALID_CHARACTER"},
]
TURKISH = ("tr-TR-x-icu", "tr-x-icu", "tr-CY-x-icu")


@pytest.fixture
def database(clean_database: Database) -> Database:
    return clean_database


class Context:
    """One Factory, one Product (minimum Score 50, Expected Count 12) and one Batch."""

    def __init__(self, database: Database, code: str = "1") -> None:
        self.database = database
        self.factory_id = configuration.create_factory(
            database, code=f"F{code}", name=f"Synthetic factory {code}"
        ).id
        self.product_id = configuration.create_product(
            database, factory_id=self.factory_id, code=f"P{code}", name=f"Synthetic product {code}"
        ).id
        configuration.create_barcode_profile_version(
            database,
            product_id=self.product_id,
            min_camera_score=Decimal("50"),
            expected_camera_count=12,
            barcode_format={},
        )
        self.batch_id = self.batch(f"B{code}")

    def batch(self, code: str) -> uuid.UUID:
        return batches.create_batch(self.database, factory_id=self.factory_id, code=code).id


def _event(
    context: Context,
    barcode: str,
    fields: object = None,
    issues: object = None,
    *,
    event: uuid.UUID | None = None,
    batch_id: uuid.UUID | None = None,
    score: str = "90",
    count: int = 12,
) -> ScanEvent:
    return ScanEvent.create(
        source_event_id=event or uuid.uuid4(),
        product_id=context.product_id,
        batch_id=batch_id or context.batch_id,
        barcode=barcode,
        camera_score=Decimal(score),
        camera_count=count,
        captured_at=CAPTURED,
        camera_fields=fields,
        camera_field_issues=issues,
    )


def _scan(context: Context, barcode: str, fields: object = None, issues: object = None, **kw: object):  # type: ignore[no-untyped-def]
    return scan_events.process_scan_event(context.database, _event(context, barcode, fields, issues, **kw))  # type: ignore[arg-type]


def _fields(*names: str, start: int = 4) -> list[dict[str, object]]:
    return [{"position": start + i, "name": name, "value": f"v-{name}"} for i, name in enumerate(names)]


def _one(database: Database, sql: str, **params: object) -> object:
    with database.session() as session:
        return session.execute(text(sql), params).scalar_one()


def _all(database: Database, sql: str, **params: object) -> list[tuple[object, ...]]:
    with database.session() as session:
        return [tuple(row) for row in session.execute(text(sql), params)]


def _catalogue(database: Database, batch_id: uuid.UUID) -> list[tuple[object, ...]]:
    return _all(
        database,
        "SELECT source, name_key, display_name FROM batch_field_catalog WHERE batch_id = :b ORDER BY ordinal",
        b=batch_id,
    )


def _history(database: Database, event: uuid.UUID) -> tuple[object, object]:
    rows = _all(
        database,
        "SELECT camera_fields, camera_field_issues FROM scan_history WHERE source_event_id = :e",
        e=event,
    )
    assert len(rows) == 1
    return rows[0][0], rows[0][1]


def _counts(database: Database) -> dict[str, int]:
    return {
        table: int(_one(database, f"SELECT count(*) FROM {table}"))  # type: ignore[call-overload]
        for table in (
            "event_receipts",
            "global_barcodes",
            "scan_decisions",
            "reject_requests",
            "scan_history",
            "batch_field_catalog",
        )
    }


# --- persistence with History ON (D6) ------------------------------------------------


def test_history_on_stores_the_accepted_fields_and_issues_exactly_and_returns_them(
    database: Database,
) -> None:
    context = Context(database)
    fields = [
        *FIELDS,
        {"position": 10, "name": "Customer", "value": " A=B 中文 "},
        {"position": 11, "name": "DN", "value": ""},
    ]

    processed = _scan(context, "THA7693650", fields, ISSUES)

    stored_fields, stored_issues = _history(database, processed.source_event_id)
    assert stored_fields == fields
    assert stored_issues == ISSUES
    assert processed.traceability_recorded is True
    assert (processed.camera_fields, processed.camera_field_issues) == (fields, ISSUES)
    assert processed.uncatalogued_field_names == ()
    assert _one(database, "SELECT fingerprint_version FROM event_receipts") == 3
    # Text, never numbers: the leading zeros are kept.
    assert _one(database, "SELECT jsonb_typeof(camera_fields -> 0 -> 'value') FROM scan_history") == "string"


def test_an_event_without_fields_keeps_version_2_and_stores_nothing_extra(database: Database) -> None:
    context = Context(database)

    processed = _scan(context, "SYN-PLAIN")

    assert _one(database, "SELECT fingerprint_version FROM event_receipts") == 2
    assert _history(database, processed.source_event_id) == (None, None)
    assert processed.traceability_recorded is True
    assert (processed.camera_fields, processed.camera_field_issues) == (None, None)
    assert _catalogue(database, context.batch_id) == []


# --- History OFF (D6) -----------------------------------------------------------------


def test_history_off_keeps_no_fields_issues_or_catalogue_but_every_mandatory_record(
    database: Database,
) -> None:
    context = Context(database)
    history_setting.set_history_setting(database, enabled=False)
    event = _event(context, "SYN-OFF", FIELDS, ISSUES, score="1")

    processed = scan_events.process_scan_event(database, event)
    replayed = scan_events.process_scan_event(database, event)

    assert processed.traceability_recorded is False
    assert (processed.camera_fields, processed.camera_field_issues) == (None, None)
    assert (replayed.replayed, replayed.camera_fields, replayed.camera_field_issues) == (True, None, None)
    assert _counts(database) == {
        "event_receipts": 1,
        "global_barcodes": 1,
        "scan_decisions": 1,
        "reject_requests": 1,
        "scan_history": 0,
        "batch_field_catalog": 0,
    }
    # The receipt still binds the content: a changed value is a conflict, not a replay.
    assert _one(database, "SELECT fingerprint_version FROM event_receipts") == 3
    changed = _event(
        context, "SYN-OFF", [{**FIELDS[0], "value": "00114504"}, FIELDS[1]], ISSUES,
        event=event.observation.source_event_id, score="1",
    )
    with pytest.raises(IdempotencyConflictError):
        scan_events.process_scan_event(database, changed)
    # Nothing of the values reached any column.
    dump = str(_all(database, "SELECT * FROM reject_requests")) + str(_all(database, "SELECT * FROM event_receipts"))
    assert "00114503" not in dump and "100 Plus" not in dump


# --- core safety: extras never change a decision (D2) -----------------------------


@pytest.mark.parametrize(
    ("score", "count", "expected"),
    [("1", 12, (RedReason.LOW_SCORE,)), ("90", 5, (RedReason.COUNT_TOO_SHORT,))],
)
def test_a_red_scan_with_malformed_extras_is_red_with_exactly_one_reject_request(
    database: Database, score: str, count: int, expected: tuple[RedReason, ...]
) -> None:
    context = Context(database)

    processed = _scan(context, "SYN-RED-EXTRAS", FIELDS, ISSUES, score=score, count=count)
    plain = _scan(context, "SYN-RED-PLAIN", score=score, count=count)

    assert (processed.result, processed.reasons) == (ScanResult.RED, expected) == (plain.result, plain.reasons)
    assert processed.reject_request is not None
    assert processed.reject_request.state is RejectState.PENDING
    assert _counts(database)["reject_requests"] == 2


def test_duplicate_barcode_with_different_extras_is_red_duplicate(database: Database) -> None:
    context = Context(database)
    _scan(context, "SYN-DUP-EXTRAS", FIELDS)

    again = _scan(context, "SYN-DUP-EXTRAS", _fields("Other"))

    assert (again.result, again.reasons) == (ScanResult.RED, (RedReason.DUPLICATE,))
    assert _counts(database)["global_barcodes"] == 1


# --- replay (R-02 to R-07, R-10) ------------------------------------------------------


def test_replay_returns_the_stored_lists_and_repeats_no_side_effect(database: Database) -> None:
    context = Context(database)
    event = _event(context, "SYN-REPLAY", FIELDS, ISSUES)
    first = scan_events.process_scan_event(database, event)
    before = _counts(database)

    again = scan_events.process_scan_event(database, event)

    assert again.replayed is True
    assert (again.camera_fields, again.camera_field_issues) == (first.camera_fields, first.camera_field_issues)
    assert again.uncatalogued_field_names == first.uncatalogued_field_names
    assert _counts(database) == before


CONFLICTS = {
    "value": ([{**FIELDS[0], "value": "00114504"}, FIELDS[1]], ISSUES),
    "name spelling": ([{**FIELDS[0], "name": "sap"}, FIELDS[1]], ISSUES),
    "issue code": (FIELDS, [*ISSUES[:3], {**ISSUES[3], "code": "VALUE_TOO_LONG"}]),
    "issue added": (FIELDS, [*ISSUES, {"position": 10, "name": None, "code": "SEGMENT_EMPTY"}]),
    "issue removed": (FIELDS, ISSUES[:3]),
    "extras dropped": (None, None),
}


@pytest.mark.parametrize("change", list(CONFLICTS), ids=list(CONFLICTS))
def test_the_same_event_id_with_changed_fields_or_issues_is_a_conflict(database: Database, change: str) -> None:
    context = Context(database)
    event = _event(context, "SYN-CONFLICT", FIELDS, ISSUES)
    scan_events.process_scan_event(database, event)
    before = _counts(database)
    fields, issues = CONFLICTS[change]

    with pytest.raises(IdempotencyConflictError):
        scan_events.process_scan_event(
            database, _event(context, "SYN-CONFLICT", fields, issues, event=event.observation.source_event_id)
        )

    assert _counts(database) == before


def test_a_version_2_event_resent_with_extras_is_a_conflict_and_with_empty_lists_a_replay(
    database: Database,
) -> None:
    context = Context(database)
    plain = _event(context, "SYN-V2")
    scan_events.process_scan_event(database, plain)
    same_id = plain.observation.source_event_id

    with pytest.raises(IdempotencyConflictError):
        scan_events.process_scan_event(database, _event(context, "SYN-V2", FIELDS, event=same_id))
    replay = scan_events.process_scan_event(database, _event(context, "SYN-V2", [], [], event=same_id))

    assert replay.replayed is True
    assert _one(database, "SELECT fingerprint_version FROM event_receipts") == 2


class _AnswerLost:
    """A Database whose COMMIT succeeds on the server while its answer is lost."""

    def __init__(self, database: Database) -> None:
        self._database = database

    def transaction(self):  # type: ignore[no-untyped-def]
        database = self._database

        class _Transaction:
            def __enter__(self):  # type: ignore[no-untyped-def]
                self._inner = database.transaction()
                return self._inner.__enter__()

            def __exit__(self, *exc_info: object) -> None:
                self._inner.__exit__(*exc_info)  # type: ignore[arg-type]
                if exc_info[0] is None:
                    raise DatabaseCommitOutcomeUnknownError()

        return _Transaction()

    def session(self):  # type: ignore[no-untyped-def]
        return self._database.session()


def test_an_unknown_commit_outcome_of_a_version_3_event_is_reconciled_with_its_own_version(
    database: Database,
) -> None:
    context = Context(database)
    event = _event(context, "SYN-LOST", FIELDS, ISSUES)

    processed = scan_events.process_scan_event(_AnswerLost(database), event)  # type: ignore[arg-type]

    assert processed.replayed is False
    assert processed.camera_fields == FIELDS


# --- catalogue: case-insensitive identity, first spelling, order ----------------------


def test_sap_sap_and_sap_share_one_column_with_the_first_committed_spelling(database: Database) -> None:
    context = Context(database)
    first = _scan(context, "SYN-C1", _fields("SAP"))
    _scan(context, "SYN-C2", _fields("sap"))
    _scan(context, "SYN-C3", _fields("Sap"))
    _scan(context, "SYN-C4", _fields("Index"))
    _scan(context, "SYN-C5", _fields("index"))
    _scan(context, "SYN-C6", _fields("INDEX"))

    assert _catalogue(database, context.batch_id) == [("CAMERA", "sap", "SAP"), ("CAMERA", "index", "Index")]
    assert _one(database, "SELECT first_source_event_id FROM batch_field_catalog WHERE name_key = 'sap'") == (
        first.source_event_id
    )
    # Each scan keeps its own spelling.
    assert _all(
        database, "SELECT camera_fields -> 0 ->> 'name' FROM scan_history ORDER BY created_at, barcode"
    ) == [("SAP",), ("sap",), ("Sap",), ("Index",), ("index",), ("INDEX",)]


def test_catalogue_is_scoped_to_the_batch_and_ordered_by_discovery(database: Database) -> None:
    context = Context(database)
    other = context.batch("B-OTHER")
    _scan(context, "SYN-O1", _fields("Zeta", "Alpha"))
    _scan(context, "SYN-O2", _fields("Mid"))
    _scan(context, "SYN-O3", _fields("Alpha"), batch_id=other)

    # Within one discovering scan the names are inserted in key order.
    assert [row[2] for row in _catalogue(database, context.batch_id)] == ["Alpha", "Zeta", "Mid"]
    assert [row[2] for row in _catalogue(database, other)] == ["Alpha"]


def test_a_scan_without_a_batch_adds_nothing_to_any_catalogue(database: Database) -> None:
    context = Context(database)
    event = ScanEvent.create(
        source_event_id=uuid.uuid4(), product_id=context.product_id, batch_id=None, barcode="SYN-NOBATCH",
        camera_score=Decimal("90"), camera_count=12, captured_at=CAPTURED, camera_fields=FIELDS,
    )

    processed = scan_events.process_scan_event(database, event)

    assert processed.camera_fields == FIELDS
    assert _counts(database)["batch_field_catalog"] == 0


def test_the_catalogue_route_lists_columns_in_order_and_survives_a_new_connection(
    database: Database, make_app: Callable[..., FastAPI]
) -> None:
    context = Context(database)
    _scan(context, "SYN-R1", _fields("SAP", "Model"))
    _scan(context, "SYN-R2", _fields("model", "Line"))

    restarted = Database(TEST_DATABASE_URL)  # a new engine, as after a restart
    try:
        listed = batches.list_batch_fields(restarted, context.batch_id)
    finally:
        restarted.dispose()
    app = make_app(database_url=TEST_DATABASE_URL)
    with loopback_client(app) as client:
        response = client.get(f"/api/v1/batches/{context.batch_id}/fields")
        missing = client.get(f"/api/v1/batches/{uuid.uuid4()}/fields")

    body = response.json()
    assert response.status_code == 200
    assert [item["display_name"] for item in body["items"]] == ["Model", "SAP", "Line"]
    assert [item.display_name for item in listed] == ["Model", "SAP", "Line"]
    assert body["column_set_version"] == max(item["ordinal"] for item in body["items"])
    assert missing.status_code == 404


# --- L-01 to L-05: locale independence ---------------------------------------------------


@pytest.fixture
def turkish(database: Database) -> str:
    found = _all(database, "SELECT collname FROM pg_collation WHERE collname = ANY(:names)", names=list(TURKISH))
    if not found:
        pytest.fail(
            "No Turkish ICU collation is installed, so the locale-independence property cannot be"
            " demonstrated here (design revision 3, section 12.3a).",
            pytrace=False,
        )
    return '"' + str(found[0][0]) + '"'


def test_l01_the_environment_exposes_the_turkish_hazard(database: Database, turkish: str) -> None:
    assert _one(database, f"SELECT lower('I' COLLATE {turkish})") == "ı"


def test_l02_the_check_expression_folds_turkish_collated_input_as_ascii(database: Database, turkish: str) -> None:
    folded = _all(
        database,
        f"SELECT lower((v COLLATE {turkish}) COLLATE \"C\") FROM unnest(ARRAY['I', 'INDEX', 'Index', 'SAP', 'Sap']) AS v",
    )
    assert [row[0] for row in folded] == ["i", "index", "index", "sap", "sap"]


def test_l03_turkish_collated_inserts_resolve_to_one_identity(database: Database, turkish: str) -> None:
    context = Context(database)
    scan = _scan(context, "SYN-L03", _fields("Index"))
    statement = (
        "INSERT INTO batch_field_catalog (batch_id, source, name_key, display_name, first_source_event_id)"
        f" VALUES (:b, 'CAMERA', lower((:d COLLATE {turkish}) COLLATE \"C\"), :d COLLATE {turkish}, :e)"
        " ON CONFLICT (batch_id, source, name_key) DO NOTHING"
    )
    with database.transaction() as session:
        for spelling in ("INDEX", "index", "Index", "SAP", "Sap", "sap"):
            session.execute(text(statement), {"b": context.batch_id, "d": spelling, "e": scan.source_event_id})

    assert _catalogue(database, context.batch_id) == [("CAMERA", "index", "Index"), ("CAMERA", "sap", "SAP")]


def test_l04_identity_columns_index_and_check_are_all_under_the_c_collation(database: Database) -> None:
    c_collation = _one(database, "SELECT oid FROM pg_collation WHERE collname = 'C' AND collnamespace = 'pg_catalog'::regnamespace")
    columns = dict(
        _all(  # type: ignore[arg-type]
            database,
            "SELECT attname, attcollation FROM pg_attribute WHERE attrelid = 'batch_field_catalog'::regclass"
            " AND attname IN ('source', 'name_key', 'display_name')",
        )
    )
    assert columns == {"source": c_collation, "name_key": c_collation, "display_name": c_collation}
    # indcollation lists the collation of each key column: batch_id (none), source, name_key.
    collations = _one(
        database,
        "SELECT array_to_string(indcollation::oid[], ',') FROM pg_index"
        " WHERE indexrelid = 'pk_batch_field_catalog'::regclass",
    )
    assert collations == f"0,{c_collation},{c_collation}"
    check = _one(
        database,
        "SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conname = 'ck_batch_field_catalog_name_key_folded'",
    )
    assert 'COLLATE "C"' in str(check)


@pytest.mark.parametrize(
    ("display", "key"),
    [("Index", "ındex"), ("Index", "Index"), ("SAP", "SAP"), ("İndex", "i̇ndex"), ("ındex", "ındex"), ("S AP", "s ap")],
)
def test_l05_a_key_that_is_not_the_c_fold_of_its_spelling_is_refused(
    database: Database, display: str, key: str
) -> None:
    context = Context(database)
    scan = _scan(context, "SYN-L05")

    with pytest.raises(IntegrityError), database.transaction() as session:
        session.execute(
            text(
                "INSERT INTO batch_field_catalog (batch_id, source, name_key, display_name, first_source_event_id)"
                " VALUES (:b, 'CAMERA', :k, :d, :e)"
            ),
            {"b": context.batch_id, "k": key, "d": display, "e": scan.source_event_id},
        )


def test_the_schema_refuses_an_unknown_source_and_non_array_json(database: Database) -> None:
    context = Context(database)
    scan = _scan(context, "SYN-SCHEMA")

    with pytest.raises(IntegrityError), database.transaction() as session:
        session.execute(
            text(
                "INSERT INTO batch_field_catalog (batch_id, source, name_key, display_name, first_source_event_id)"
                " VALUES (:b, 'OTHER', 'sap', 'SAP', :e)"
            ),
            {"b": context.batch_id, "e": scan.source_event_id},
        )
    with pytest.raises(IntegrityError), database.transaction() as session:
        session.execute(
            text("UPDATE scan_history SET camera_fields = '{\"SAP\": \"1\"}'::jsonb WHERE source_event_id = :e"),
            {"e": scan.source_event_id},
        )


# --- concurrency (C-04, C-05, C-07) ------------------------------------------------------


def _hold_open(database: Database, event: ScanEvent, reached: threading.Event, release: threading.Event) -> object:
    """Processes an event in a transaction that stays open until released."""
    with database.transaction() as session:
        processed = scan_events.process_in_transaction(session, event)
        reached.set()
        assert release.wait(timeout=20)
    return processed


def test_c04_concurrent_discovery_of_sap_and_sap_waits_and_yields_one_column(database: Database) -> None:
    context = Context(database)
    reached, release = threading.Event(), threading.Event()
    first = _event(context, "SYN-CC1", _fields("SAP"))
    second = _event(context, "SYN-CC2", _fields("sap"))

    with ThreadPoolExecutor(max_workers=2) as pool:
        holder = pool.submit(_hold_open, database, first, reached, release)
        assert reached.wait(timeout=20)
        waiter = pool.submit(scan_events.process_scan_event, database, second)
        # The second discovery waits for the Batch lock held by the first transaction.
        with pytest.raises(TimeoutError):
            waiter.result(timeout=1.5)
        release.set()
        holder.result(timeout=20)
        processed = waiter.result(timeout=20)

    assert processed.uncatalogued_field_names == ()
    assert _catalogue(database, context.batch_id) == [("CAMERA", "sap", "SAP")]


def test_c05_opposite_discovery_orders_do_not_deadlock(database: Database) -> None:
    for round_number in range(5):
        context = Context(database, f"D{round_number}")
        events = [
            _event(context, f"SYN-DL-{round_number}-1", _fields("Alpha", "Beta")),
            _event(context, f"SYN-DL-{round_number}-2", _fields("Beta", "Alpha")),
        ]
        barrier = threading.Barrier(2)

        def attempt(event: ScanEvent) -> object:
            barrier.wait(timeout=10)
            return scan_events.process_scan_event(database, event)

        with ThreadPoolExecutor(max_workers=2) as pool:
            list(pool.map(attempt, events))

        assert [row[1] for row in _catalogue(database, context.batch_id)] == ["alpha", "beta"]


def _fill(context: Context, count: int) -> None:
    names = [f"F{n:02d}" for n in range(count)]
    for chunk_start in range(0, count, 32):
        chunk = names[chunk_start : chunk_start + 32]
        _scan(context, f"SYN-FILL-{chunk_start}", _fields(*chunk))


def test_c07_the_64_entry_limit_is_exact_under_concurrency_and_reported(database: Database) -> None:
    context = Context(database)
    _fill(context, MAX_CATALOGUE_ENTRIES - 1)
    reached, release = threading.Event(), threading.Event()
    first = _event(context, "SYN-LIMIT-1", _fields("Sixty4"))
    second = _event(context, "SYN-LIMIT-2", _fields("Sixty5"))

    with ThreadPoolExecutor(max_workers=2) as pool:
        holder = pool.submit(_hold_open, database, first, reached, release)
        assert reached.wait(timeout=20)
        waiter = pool.submit(scan_events.process_scan_event, database, second)
        with pytest.raises(TimeoutError):
            waiter.result(timeout=1.5)
        release.set()
        held = holder.result(timeout=20)
        processed = waiter.result(timeout=20)

    assert held.uncatalogued_field_names == ()  # type: ignore[attr-defined]
    assert processed.uncatalogued_field_names == ("Sixty5",)
    assert _counts(database)["batch_field_catalog"] == MAX_CATALOGUE_ENTRIES
    # Still stored with its scan, and a replay reports the same.
    assert _history(database, processed.source_event_id)[0] == _fields("Sixty5")
    assert scan_events.process_scan_event(database, second).uncatalogued_field_names == ("Sixty5",)
    # An already-known name still maps to its column when the catalogue is full.
    assert _scan(context, "SYN-LIMIT-3", _fields("f00", "Sixty4")).uncatalogued_field_names == ()


def test_history_off_scan_with_a_new_name_does_not_touch_the_catalogue(database: Database) -> None:
    context = Context(database)
    _scan(context, "SYN-ON", _fields("SAP"))
    history_setting.set_history_setting(database, enabled=False)

    _scan(context, "SYN-OFF-NEW", _fields("NewName"))

    assert _catalogue(database, context.batch_id) == [("CAMERA", "sap", "SAP")]


# --- HTTP round trip ------------------------------------------------------------------------


@pytest.fixture
def api(database: Database, make_app: Callable[..., FastAPI]) -> Iterator[TestClient]:
    app = make_app(database_url=TEST_DATABASE_URL, internal_fake_scan_enabled=True)
    with loopback_client(app) as client:
        yield client


def test_http_round_trip_returns_the_lists_and_201_then_200(database: Database, api: TestClient) -> None:
    context = Context(database)
    body = {
        "source_event_id": str(uuid.uuid4()),
        "product_id": str(context.product_id),
        "batch_id": str(context.batch_id),
        "barcode": "THA7693650",
        "camera_score": 92,
        "camera_count": 12,
        "captured_at": "2026-01-02T03:04:05.123456+00:00",
        "camera_fields": FIELDS,
        "camera_field_issues": ISSUES,
    }

    first = api.post("/api/v1/internal/fake/scan-events", json=body)
    again = api.post("/api/v1/internal/fake/scan-events", json=body)
    changed = api.post(
        "/api/v1/internal/fake/scan-events",
        json={**body, "camera_fields": [{**FIELDS[0], "value": "SECRET-CHANGED"}, FIELDS[1]]},
    )

    assert (first.status_code, again.status_code, changed.status_code) == (201, 200, 409)
    assert first.json()["camera_fields"] == FIELDS
    assert first.json()["camera_field_issues"] == ISSUES
    assert first.json()["traceability_recorded"] is True
    assert first.json()["uncatalogued_field_names"] == []
    assert {**again.json(), "replayed": False} == first.json()
    assert "SECRET-CHANGED" not in changed.text


# --- P1-2: refused issue metadata writes nothing; valid metadata in both History modes -------

INVALID_ISSUE_LISTS = {
    "NAME_RESERVED with SAP": [{"position": 5, "name": "SAP", "code": "NAME_RESERVED"}],
    "NAME_RESERVED with the exact core name": [{"position": 5, "name": "Count", "code": "NAME_RESERVED"}],
    "ISSUES_TRUNCATED alone": [{"position": 5, "name": None, "code": "ISSUES_TRUNCATED"}],
    "ISSUES_TRUNCATED not last": [
        *[{"position": p, "name": None, "code": "SEGMENT_EMPTY"} for p in range(10, 40)],
        {"position": 40, "name": None, "code": "ISSUES_TRUNCATED"},
        {"position": 41, "name": None, "code": "SEGMENT_EMPTY"},
    ],
}


def _http_body(context: Context, barcode: str, issues: list[dict[str, object]]) -> dict[str, object]:
    return {
        "source_event_id": str(uuid.uuid4()),
        "product_id": str(context.product_id),
        "batch_id": str(context.batch_id),
        "barcode": barcode,
        "camera_score": 40,
        "camera_count": 12,
        "captured_at": "2026-01-02T03:04:05.123456+00:00",
        "camera_fields": FIELDS,
        "camera_field_issues": issues,
    }


@pytest.mark.parametrize("history", [True, False], ids=["history-on", "history-off"])
@pytest.mark.parametrize("case", list(INVALID_ISSUE_LISTS), ids=list(INVALID_ISSUE_LISTS))
def test_refused_issue_metadata_is_422_and_leaves_no_trace(
    database: Database, api: TestClient, case: str, history: bool
) -> None:
    context = Context(database)
    history_setting.set_history_setting(database, enabled=history)
    before = _counts(database)

    response = api.post(
        "/api/v1/internal/fake/scan-events", json=_http_body(context, "SYN-P12-REFUSED", INVALID_ISSUE_LISTS[case])
    )

    assert response.status_code == 422
    assert "00114503" not in response.text and "SYN-P12-REFUSED" not in response.text
    # Nothing was written: no receipt, no Barcode key, no decision, no Reject Request, no History, no column.
    assert _counts(database) == before == {
        "event_receipts": 0,
        "global_barcodes": 0,
        "scan_decisions": 0,
        "reject_requests": 0,
        "scan_history": 0,
        "batch_field_catalog": 0,
    }


@pytest.mark.parametrize("history", [True, False], ids=["history-on", "history-off"])
def test_valid_issue_metadata_with_the_truncation_marker_is_recorded_per_history_mode(
    database: Database, api: TestClient, history: bool
) -> None:
    context = Context(database)
    history_setting.set_history_setting(database, enabled=history)
    issues = [
        {"position": 7, "name": "score", "code": "NAME_RESERVED"},
        *[{"position": p, "name": None, "code": "SEGMENT_WITHOUT_SEPARATOR"} for p in range(8, 38)],
        {"position": 38, "name": None, "code": "ISSUES_TRUNCATED"},
    ]
    assert len(issues) == 32

    response = api.post("/api/v1/internal/fake/scan-events", json=_http_body(context, "SYN-P12-VALID", issues))

    body = response.json()
    assert response.status_code == 201
    assert (body["result"], body["reasons"]) == ("RED", ["LOW_SCORE"])
    assert body["traceability_recorded"] is history
    assert body["history_recorded"] is history
    assert body["camera_field_issues"] == (issues if history else None)
    assert body["camera_fields"] == (FIELDS if history else None)
    counts = _counts(database)
    assert (counts["reject_requests"], counts["scan_history"]) == (1, 1 if history else 0)
    assert counts["batch_field_catalog"] == (2 if history else 0)
