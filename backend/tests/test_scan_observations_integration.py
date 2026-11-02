"""Global Barcode uniqueness and event idempotency against the real PostgreSQL test database.

Skipped unless STV2_TEST_DATABASE_URL is set. The database is reached only
through the guarded fixtures in tests/conftest.py, which refuse anything but the
dedicated local test database, apply every migration once for this module, empty
the application tables after each test and remove the schema at the end.
Synthetic data only.

These tests check the claim (first occurrence or duplicate) and the receipt.
Nothing here is a scan result: Phase 1.1D evaluates no Score, Count or format.
"""

import threading
import time
import uuid
from collections.abc import Callable
from concurrent.futures import ThreadPoolExecutor
from decimal import Decimal

import pytest
from fastapi import FastAPI
from sqlalchemy import text
from sqlalchemy.exc import IntegrityError
from sqlalchemy.orm import Session

from app.application import batches
from app.application import product_configuration as configuration
from app.application import scan_observations as use_cases
from app.config import Settings
from app.domain.scan_observation import BarcodeClaim, ScanObservation
from app.infrastructure.database import (
    Database,
    DatabaseCommitOutcomeUnknownError,
    DatabaseTransactionError,
)
from tests.conftest import loopback_client
from tests.database_support import TEST_DATABASE_URL

pytestmark = pytest.mark.skipif(
    not TEST_DATABASE_URL,
    reason="PostgreSQL integration not verified: STV2_TEST_DATABASE_URL is not set",
)

FIRST = BarcodeClaim.FIRST_OCCURRENCE
DUPLICATE = BarcodeClaim.DUPLICATE
NOT_APPLICABLE = BarcodeClaim.NOT_APPLICABLE
OBSERVATIONS = "/api/v1/internal/fake/scan-observations"


@pytest.fixture
def database(clean_database: Database) -> Database:
    return clean_database


class Context:
    """One Factory with a Product (threshold 30, Expected Count 12) and a Batch."""

    def __init__(self, database: Database, code: str = "1") -> None:
        self.database = database
        self.factory_id = configuration.create_factory(
            database, code=f"F{code}", name=f"Synthetic factory {code}"
        ).id
        self.product_id = self.product(f"P{code}")
        self.batch_id = self.batch(f"B{code}")

    def product(self, code: str, *, score: str = "30", count: int = 12) -> uuid.UUID:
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


def _observation(
    context: Context,
    barcode: str,
    *,
    event: uuid.UUID | None = None,
    product_id: uuid.UUID | None = None,
    batch_id: object = _UNSET,
    score: str = "90",
    count: int = 12,
) -> ScanObservation:
    return ScanObservation.create(
        source_event_id=event or uuid.uuid4(),
        product_id=product_id or context.product_id,
        batch_id=context.batch_id if batch_id is _UNSET else batch_id,
        barcode=barcode,
        camera_score=Decimal(score),
        camera_count=count,
    )


def _record(context: Context, barcode: str, **kwargs: object) -> use_cases.RecordedObservation:
    return use_cases.record_observation(
        context.database,
        _observation(context, barcode, **kwargs),  # type: ignore[arg-type]
    )


def _count(database: Database, table: str) -> int:
    with database.session() as session:
        return session.execute(text(f"SELECT count(*) FROM {table}")).scalar_one()


def _keys(database: Database) -> list[tuple[str, uuid.UUID]]:
    with database.session() as session:
        return [
            (row.barcode, row.first_source_event_id)
            for row in session.execute(
                text(
                    "SELECT barcode, first_source_event_id FROM global_barcodes"
                    ' ORDER BY barcode COLLATE "C"'
                )
            )
        ]


def _snapshot(database: Database) -> tuple[list[tuple[object, ...]], list[tuple[object, ...]]]:
    """Every column of every row of both stores."""
    with database.session() as session:
        keys = session.execute(text('SELECT * FROM global_barcodes ORDER BY barcode COLLATE "C"'))
        receipts = session.execute(text("SELECT * FROM event_receipts ORDER BY source_event_id"))
        return [tuple(row) for row in keys], [tuple(row) for row in receipts]


def _wait_until_blocked(database: Database, minimum: int = 1) -> None:
    """Returns once at least `minimum` sessions of this test wait on a lock."""
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline:
        with database.session() as session:
            waiting = session.execute(
                text(
                    "SELECT count(*) FROM pg_stat_activity"
                    " WHERE datname = current_database() AND wait_event_type = 'Lock'"
                )
            ).scalar_one()
        if waiting >= minimum:
            return
        time.sleep(0.02)
    pytest.fail("no session started waiting on a lock")


# --- the schema as PostgreSQL holds it ---------------------------------------


def test_database_compares_the_key_byte_for_byte_and_counts_code_points(
    database: Database,
) -> None:
    with database.session() as session:
        encoding = session.execute(text("SHOW server_encoding")).scalar_one()
        collation = session.execute(
            text(
                "SELECT collation_name FROM information_schema.columns"
                " WHERE table_schema = current_schema()"
                " AND table_name = 'global_barcodes' AND column_name = 'barcode'"
            )
        ).scalar_one()
        deterministic = session.execute(
            text("SELECT collisdeterministic FROM pg_collation WHERE collname = 'C'")
        ).scalar_one()
        lengths = session.execute(
            text("SELECT char_length(:emoji), octet_length(:emoji), char_length(:combined)"),
            {"emoji": "😀", "combined": "é"},
        ).one()

    # Verified, not assumed: code-point counting needs UTF-8, and the key column
    # does not use the default collation of the database.
    assert encoding == "UTF8"
    assert collation == "C"
    assert deterministic is True
    assert tuple(lengths) == (1, 4, 2)


def test_stores_have_exactly_the_reviewed_constraints(database: Database) -> None:
    with database.session() as session:
        constraints = {
            (row.table, row.conname, row.contype)
            for row in session.execute(
                text(
                    'SELECT conrelid::regclass::text AS "table", conname, contype::text'
                    " FROM pg_constraint"
                    " WHERE conrelid IN ('global_barcodes'::regclass, 'event_receipts'::regclass)"
                    # PostgreSQL 18 also lists NOT NULL here; those are per column.
                    " AND contype::text <> 'n'"
                )
            )
        }
        triggers = session.execute(
            text(
                "SELECT count(*) FROM pg_trigger WHERE NOT tgisinternal AND tgrelid IN"
                " ('global_barcodes'::regclass, 'event_receipts'::regclass)"
            )
        ).scalar_one()

    assert constraints == {
        ("global_barcodes", "pk_global_barcodes", "p"),
        ("global_barcodes", "uq_global_barcodes_first_source_event_id", "u"),
        ("global_barcodes", "fk_global_barcodes_first_source_event_id_event_receipts", "f"),
        ("global_barcodes", "ck_global_barcodes_barcode_length", "c"),
        ("event_receipts", "pk_event_receipts", "p"),
        ("event_receipts", "fk_event_receipts_product_id_products", "f"),
        ("event_receipts", "fk_event_receipts_profile_version_id_barcode_profile_versions", "f"),
        ("event_receipts", "fk_event_receipts_batch_id_batches", "f"),
        # Revision 0009: the submitting station (nullable).
        ("event_receipts", "fk_event_receipts_station_id_stations", "f"),
        ("event_receipts", "ck_event_receipts_fingerprint_version_positive", "c"),
        ("event_receipts", "ck_event_receipts_fingerprint_is_sha256_hex", "c"),
        ("event_receipts", "ck_event_receipts_barcode_claim_known", "c"),
    }
    # No expiry mechanism: no trigger, and no column to expire by (test_migrations).
    assert triggers == 0


def _insert_receipt(session: Session, context: Context, **changes: object) -> uuid.UUID:
    values: dict[str, object] = {
        "id": uuid.uuid4(),
        "version": 1,
        "fingerprint": "0" * 64,
        "product": context.product_id,
        "claim": "FIRST_OCCURRENCE",
    }
    values.update(changes)
    session.execute(
        text(
            "INSERT INTO event_receipts (source_event_id, fingerprint_version, fingerprint,"
            " product_id, profile_version_id, barcode_claim)"
            " VALUES (:id, :version, :fingerprint, :product,"
            " (SELECT id FROM barcode_profile_versions WHERE product_id = :product), :claim)"
        ),
        values,
    )
    return values["id"]  # type: ignore[return-value]


@pytest.mark.parametrize(
    "changes",
    [
        {"claim": "PASS"},
        {"claim": ""},
        {"claim": "first_occurrence"},
        {"fingerprint": "0" * 63},
        {"fingerprint": "G" * 64},
        {"fingerprint": "A" * 64},
        {"version": 0},
        {"product": uuid.uuid4()},
    ],
)
def test_database_refuses_a_malformed_receipt(
    database: Database, changes: dict[str, object]
) -> None:
    context = Context(database)

    with pytest.raises(IntegrityError):
        with database.session() as session:
            _insert_receipt(session, context, **changes)

    assert _count(database, "event_receipts") == 0


@pytest.mark.parametrize("barcode", ["", "x" * 257, "😀" * 257])
def test_database_itself_refuses_an_empty_or_over_long_key(
    database: Database, barcode: str
) -> None:
    context = Context(database)

    with pytest.raises(IntegrityError):
        with database.session() as session:
            event = _insert_receipt(session, context)
            session.execute(
                text("INSERT INTO global_barcodes (barcode, first_source_event_id) VALUES (:b, :e)"),
                {"b": barcode, "e": event},
            )

    assert _count(database, "global_barcodes") == 0


def test_database_itself_refuses_a_second_row_for_a_key_or_for_an_event(
    database: Database,
) -> None:
    context = Context(database)
    first = _record(context, "SYN-A")

    with database.session() as session:
        other = _insert_receipt(session, context)
        with pytest.raises(IntegrityError):
            session.execute(
                text("INSERT INTO global_barcodes (barcode, first_source_event_id) VALUES (:b, :e)"),
                {"b": "SYN-A", "e": other},
            )
    with pytest.raises(IntegrityError):
        with database.session() as session:
            # One event cannot occupy two keys.
            session.execute(
                text("INSERT INTO global_barcodes (barcode, first_source_event_id) VALUES (:b, :e)"),
                {"b": "SYN-B", "e": first.source_event_id},
            )
    with pytest.raises(IntegrityError):
        with database.session() as session:
            # A key cannot name an event that has no receipt.
            session.execute(
                text("INSERT INTO global_barcodes (barcode, first_source_event_id) VALUES (:b, :e)"),
                {"b": "SYN-C", "e": uuid.uuid4()},
            )

    assert _keys(database) == [("SYN-A", first.source_event_id)]


# --- first claim and duplicates ----------------------------------------------


def test_first_observation_occupies_the_key_and_leaves_a_receipt(database: Database) -> None:
    context = Context(database)
    observation = _observation(context, "SYN-0001")

    recorded = use_cases.record_observation(database, observation)

    assert recorded.barcode_claim is FIRST
    assert recorded.replayed is False
    assert recorded.source_event_id == observation.source_event_id
    assert (recorded.product_id, recorded.batch_id) == (context.product_id, context.batch_id)
    assert recorded.recorded_at.tzinfo is not None
    assert _keys(database) == [("SYN-0001", observation.source_event_id)]
    assert use_cases.get_receipt(database, observation.source_event_id) == use_cases.RecordedObservation(
        **{**recorded.__dict__, "replayed": True}
    )
    assert database.engine.pool.checkedout() == 0


def test_receipt_holds_no_scan_content(database: Database) -> None:
    context = Context(database)
    recorded = _record(context, "SYN-SECRET-CONTENT", score="77.25", count=31)

    with database.session() as session:
        row = session.execute(text("SELECT * FROM event_receipts")).mappings().one()

    assert set(row) == {
        "source_event_id",
        "fingerprint_version",
        "fingerprint",
        "product_id",
        "profile_version_id",
        "batch_id",
        "barcode_claim",
        "created_at",
        # Revision 0009: who submitted it, never what was scanned.
        "station_id",
    }
    assert row["fingerprint_version"] == 1
    assert row["barcode_claim"] == "FIRST_OCCURRENCE"
    assert row["created_at"] == recorded.recorded_at
    for value in row.values():
        assert "SYN-SECRET-CONTENT" not in str(value)
        assert "77.25" not in str(value)


def test_site_bug_001_same_factory_same_batch_same_barcode(database: Database) -> None:
    # STV2-SITE-BUG-001: two independent scans of one Barcode in one Batch.
    context = Context(database)

    first = _record(context, "SYN-SITE-001")
    second = _record(context, "SYN-SITE-001")

    assert first.source_event_id != second.source_event_id
    assert (first.barcode_claim, second.barcode_claim) == (FIRST, DUPLICATE)
    assert second.replayed is False
    assert _keys(database) == [("SYN-SITE-001", first.source_event_id)]
    assert _count(database, "event_receipts") == 2


def test_every_later_independent_observation_is_a_duplicate(database: Database) -> None:
    context = Context(database)
    first = _record(context, "SYN-A")

    later = [_record(context, "SYN-A") for _ in range(4)]

    assert [recorded.barcode_claim for recorded in later] == [DUPLICATE] * 4
    assert _keys(database) == [("SYN-A", first.source_event_id)]
    assert _count(database, "event_receipts") == 5


def test_same_barcode_under_another_product_batch_or_factory_is_a_duplicate(
    database: Database,
) -> None:
    # DUP-PRODUCT, DUP-NEWBATCH, DUP-FACTORY, DUP-PROFILE-INDEPENDENT.
    context = Context(database, "1")
    other_factory = Context(database, "2")
    other_product = context.product("P1-other", score="50", count=20)
    other_batch = context.batch("B1-other")
    first = _record(context, "SYN-GLOBAL")

    claims = [
        _record(context, "SYN-GLOBAL", product_id=other_product).barcode_claim,
        _record(context, "SYN-GLOBAL", batch_id=other_batch).barcode_claim,
        _record(context, "SYN-GLOBAL", product_id=other_product, batch_id=other_batch).barcode_claim,
        _record(context, "SYN-GLOBAL", batch_id=None).barcode_claim,
        _record(other_factory, "SYN-GLOBAL").barcode_claim,
    ]

    assert claims == [DUPLICATE] * 5
    # One key for the whole database, still naming the first event.
    assert _keys(database) == [("SYN-GLOBAL", first.source_event_id)]


def test_different_barcodes_are_independent_of_each_other(database: Database) -> None:
    context = Context(database)

    claims = [_record(context, f"SYN-{i:04d}").barcode_claim for i in range(5)]

    assert claims == [FIRST] * 5
    assert _count(database, "global_barcodes") == 5


def test_low_score_or_short_count_does_not_prevent_the_claim(database: Database) -> None:
    # STV2-SITE-BUG-001-c, DUP-REJECTED-FIRST. The Product's profile says 30 and
    # 12; nothing here evaluates them, and the key is occupied all the same.
    context = Context(database)

    below_threshold = _record(context, "SYN-LOW", score="20", count=12)
    short_count = _record(context, "SYN-SHORT", score="90", count=3)
    both = _record(context, "SYN-BOTH", score="0", count=0)
    later = [
        _record(context, barcode, score="90", count=12)
        for barcode in ("SYN-LOW", "SYN-SHORT", "SYN-BOTH")
    ]

    assert [r.barcode_claim for r in (below_threshold, short_count, both)] == [FIRST] * 3
    assert [r.barcode_claim for r in later] == [DUPLICATE] * 3
    assert _count(database, "global_barcodes") == 3


# --- exact comparison --------------------------------------------------------

DISTINCT_BARCODES = [
    "ABC",
    "abc",
    "Abc",
    "0012",
    "12",
    "012",
    "A1",
    "A1 ",
    " A1",
    "A 1",
    "A  1",
    "A\t1",
    "é",  # U+00E9
    "é",  # e + combining acute: the same glyph, different code points
    "Ａ１",  # full-width
    "ß",
    "ss",
    "SS",
    "K",
    "K",  # Kelvin sign
    "ǅ",
    "😀",
    "😀️",
    "条码",
]


def test_case_spaces_leading_zeros_and_unicode_forms_are_different_keys(
    database: Database,
) -> None:
    # DUP-EXACT. No trimming, case folding or normalization, in Python or in PostgreSQL.
    context = Context(database)
    assert len(set(DISTINCT_BARCODES)) == len(DISTINCT_BARCODES)

    first = [_record(context, barcode).barcode_claim for barcode in DISTINCT_BARCODES]
    again = [_record(context, barcode).barcode_claim for barcode in DISTINCT_BARCODES]

    assert first == [FIRST] * len(DISTINCT_BARCODES)
    assert again == [DUPLICATE] * len(DISTINCT_BARCODES)
    # Stored exactly as received.
    assert {barcode for barcode, _ in _keys(database)} == set(DISTINCT_BARCODES)
    with database.session() as session:
        stored_bytes = set(
            session.execute(text("SELECT convert_to(barcode, 'UTF8') FROM global_barcodes")).scalars()
        )
    assert {bytes(value) for value in stored_bytes} == {
        barcode.encode("utf-8") for barcode in DISTINCT_BARCODES
    }


@pytest.mark.parametrize("unit", ["x", "é", "条", "😀"])
def test_256_code_points_are_stored_and_257_are_refused(database: Database, unit: str) -> None:
    context = Context(database)
    at_limit = unit * 256

    assert _record(context, at_limit).barcode_claim is FIRST
    assert _record(context, at_limit).barcode_claim is DUPLICATE
    # One character shorter is a different key.
    assert _record(context, unit * 255).barcode_claim is FIRST
    with pytest.raises(ValueError, match="at most 256 Unicode characters"):
        _record(context, at_limit + unit)

    with database.session() as session:
        lengths = sorted(
            session.execute(text("SELECT char_length(barcode) FROM global_barcodes")).scalars()
        )
    assert lengths == [255, 256]
    assert _count(database, "event_receipts") == 3


def test_decomposed_text_of_256_code_points_is_stored_unnormalized(database: Database) -> None:
    context = Context(database)
    decomposed = "é" * 128

    assert _record(context, decomposed).barcode_claim is FIRST
    # The composed form is another key, half as long.
    assert _record(context, "é" * 128).barcode_claim is FIRST

    assert {barcode for barcode, _ in _keys(database)} == {decomposed, "é" * 128}


# --- empty read --------------------------------------------------------------


def test_empty_read_leaves_a_receipt_and_occupies_no_key(database: Database) -> None:
    # DUP-NOREAD.
    context = Context(database)
    other_batch = context.batch("B-other")

    empty = [_record(context, "") for _ in range(3)]
    empty.append(_record(context, "", batch_id=other_batch))

    assert [recorded.barcode_claim for recorded in empty] == [NOT_APPLICABLE] * 4
    assert _count(database, "global_barcodes") == 0
    assert _count(database, "event_receipts") == 4
    # Replaying one is still not a duplicate and writes nothing.
    assert _record(context, "", event=empty[0].source_event_id).replayed is True
    assert _count(database, "event_receipts") == 4


def test_whitespace_only_text_is_refused_and_writes_nothing(database: Database) -> None:
    # P-09 is open: no key, no receipt, no classification.
    context = Context(database)

    for barcode in (" ", "\t", "   ", "　"):
        with pytest.raises(ValueError, match="P-09"):
            _record(context, barcode)

    assert _snapshot(database) == ([], [])


# --- replay of the same event ------------------------------------------------


def test_same_event_and_content_returns_the_original_result_not_a_duplicate(
    database: Database,
) -> None:
    # DUP-RETRY, for a first occurrence and for an event that was itself a duplicate.
    context = Context(database)
    first = _observation(context, "SYN-RETRY")
    duplicate = _observation(context, "SYN-RETRY")
    original_first = use_cases.record_observation(database, first)
    original_duplicate = use_cases.record_observation(database, duplicate)
    before = _snapshot(database)

    for _ in range(3):
        replay_first = use_cases.record_observation(database, first)
        replay_duplicate = use_cases.record_observation(database, duplicate)

        assert replay_first.replayed and replay_duplicate.replayed
        assert replay_first.barcode_claim is FIRST
        assert replay_duplicate.barcode_claim is DUPLICATE
        assert replay_first.recorded_at == original_first.recorded_at
        assert replay_duplicate.recorded_at == original_duplicate.recorded_at

    # Nothing was written or changed by any replay.
    assert _snapshot(database) == before


def test_replay_after_a_restart_returns_the_original_result(database: Database) -> None:
    # STV2-SITE-BUG-001-b: a new process has a new engine and pool and no memory.
    assert TEST_DATABASE_URL is not None
    context = Context(database)
    observation = _observation(context, "SYN-RESTART")
    original = use_cases.record_observation(database, observation)

    restarted = Database(TEST_DATABASE_URL)
    try:
        replay = use_cases.record_observation(restarted, observation)
        independent = use_cases.record_observation(
            restarted, _observation(context, "SYN-RESTART")
        )
    finally:
        restarted.dispose()

    assert replay.replayed is True
    assert (replay.barcode_claim, replay.recorded_at) == (FIRST, original.recorded_at)
    assert independent.barcode_claim is DUPLICATE
    assert _keys(database) == [("SYN-RESTART", observation.source_event_id)]


def test_replay_is_not_recomputed_with_a_newer_profile(database: Database) -> None:
    context = Context(database)
    observation = _observation(context, "SYN-PROFILE", score="40")
    original = use_cases.record_observation(database, observation)

    newer = _profile(database, context.product_id, "95", 40)
    replay = use_cases.record_observation(database, observation)
    later = _record(context, "SYN-PROFILE-2", score="40")

    assert replay.replayed is True
    assert replay.profile_version_id == original.profile_version_id != newer
    assert replay.barcode_claim is FIRST
    # A new event records the version in force when it is recorded.
    assert later.profile_version_id == newer


def test_replay_does_not_depend_on_writing_the_score_the_same_way(database: Database) -> None:
    context = Context(database)
    event = uuid.uuid4()

    original = _record(context, "SYN-SCORE", event=event, score="90")
    replay = _record(context, "SYN-SCORE", event=event, score="90.00")

    assert (original.replayed, replay.replayed) == (False, True)


# --- same event ID, different content ----------------------------------------


def test_same_event_with_changed_content_is_a_conflict_and_changes_nothing(
    database: Database,
) -> None:
    context = Context(database)
    other_product = context.product("P-other")
    other_batch = context.batch("B-other")
    event = uuid.uuid4()
    _record(context, "SYN-ORIGINAL", event=event)
    before = _snapshot(database)

    changed: list[dict[str, object]] = [
        {"barcode": "SYN-CHANGED"},
        {"barcode": "syn-original"},
        {"barcode": "SYN-ORIGINAL "},
        {"barcode": ""},
        {"product_id": other_product},
        {"batch_id": other_batch},
        {"batch_id": None},
        {"score": "89"},
        {"count": 11},
    ]
    for changes in changed:
        barcode = changes.pop("barcode", "SYN-ORIGINAL")
        with pytest.raises(use_cases.IdempotencyConflictError):
            _record(context, barcode, event=event, **changes)  # type: ignore[arg-type]

    # No new key (not even for the changed Barcode), and the receipt is untouched.
    assert _snapshot(database) == before
    assert _keys(database) == [("SYN-ORIGINAL", event)]
    # The changed Barcode is still free for a genuine new event.
    assert _record(context, "SYN-CHANGED").barcode_claim is FIRST
    # And the original content still replays.
    assert _record(context, "SYN-ORIGINAL", event=event).replayed is True
    assert database.engine.pool.checkedout() == 0


def test_conflict_is_reported_even_when_the_new_context_is_unusable(database: Database) -> None:
    context = Context(database)
    event = uuid.uuid4()
    _record(context, "SYN-ORIGINAL", event=event)

    with pytest.raises(use_cases.IdempotencyConflictError):
        _record(context, "SYN-ORIGINAL", event=event, product_id=uuid.uuid4())


# --- Product context ---------------------------------------------------------


def test_unusable_context_is_refused_and_writes_nothing(database: Database) -> None:
    context = Context(database)
    other_factory = Context(database, "2")
    without_profile = configuration.create_product(
        database, factory_id=context.factory_id, code="P-none", name="Synthetic, no profile"
    ).id

    with pytest.raises(configuration.ProductNotFoundError):
        _record(context, "SYN-X", product_id=uuid.uuid4())
    with pytest.raises(use_cases.ProductContextNotUsableError):
        _record(context, "SYN-X", product_id=without_profile)
    with pytest.raises(batches.BatchNotFoundError):
        _record(context, "SYN-X", batch_id=uuid.uuid4())
    with pytest.raises(batches.ProductFactoryMismatchError):
        _record(context, "SYN-X", batch_id=other_factory.batch_id)

    # A refusal is not a scan outcome: no key was occupied and no receipt kept,
    # so the same Barcode is a first occurrence once the context is usable.
    assert _snapshot(database) == ([], [])
    assert _record(context, "SYN-X").barcode_claim is FIRST


def test_refused_event_id_can_be_used_once_the_context_is_usable(database: Database) -> None:
    context = Context(database)
    product_id = configuration.create_product(
        database, factory_id=context.factory_id, code="P-late", name="Synthetic, profile later"
    ).id
    event = uuid.uuid4()

    with pytest.raises(use_cases.ProductContextNotUsableError):
        _record(context, "SYN-LATE", event=event, product_id=product_id)
    _profile(database, product_id, "30", 12)

    recorded = _record(context, "SYN-LATE", event=event, product_id=product_id)

    assert (recorded.barcode_claim, recorded.replayed) == (FIRST, False)


def test_batch_product_association_is_not_required(database: Database) -> None:
    # Whether a Batch restricts its Products is undecided (P-12): not enforced.
    context = Context(database)
    with database.session() as session:
        assert session.execute(text("SELECT count(*) FROM batch_products")).scalar_one() == 0

    assert _record(context, "SYN-UNASSOCIATED").barcode_claim is FIRST


# --- rollback and failed commit ----------------------------------------------


def test_rolled_back_transaction_keeps_neither_key_nor_receipt(database: Database) -> None:
    context = Context(database)
    observation = _observation(context, "SYN-ROLLBACK")

    with pytest.raises(RuntimeError, match="synthetic"):
        with database.transaction() as session:
            inside = use_cases.claim_in_transaction(session, observation)
            assert inside.barcode_claim is FIRST
            # Visible inside the transaction, to nobody else.
            assert session.execute(text("SELECT count(*) FROM global_barcodes")).scalar_one() == 1
            assert _count(database, "global_barcodes") == 0
            raise RuntimeError("synthetic failure after the claim")

    assert _snapshot(database) == ([], [])
    # The same event and the same Barcode are both free again.
    recorded = use_cases.record_observation(database, observation)
    assert (recorded.barcode_claim, recorded.replayed) == (FIRST, False)


def test_commit_rejected_by_the_server_keeps_neither_key_nor_receipt(database: Database) -> None:
    # DB-COMMIT-FAIL (store part). A deferred constraint on a scratch table makes
    # the server answer COMMIT itself with an error: a known failure.
    context = Context(database)
    observation = _observation(context, "SYN-COMMIT-FAIL")

    with pytest.raises(DatabaseTransactionError):
        with database.transaction() as session:
            use_cases.claim_in_transaction(session, observation)
            session.execute(
                text(
                    "CREATE TEMPORARY TABLE stv2_scratch (code integer,"
                    " CONSTRAINT stv2_scratch_code UNIQUE (code) DEFERRABLE INITIALLY DEFERRED)"
                    " ON COMMIT DROP"
                )
            )
            session.execute(text("INSERT INTO stv2_scratch VALUES (1), (1)"))

    assert _snapshot(database) == ([], [])
    assert use_cases.record_observation(database, observation).barcode_claim is FIRST
    assert database.engine.pool.checkedout() == 0


def test_claim_is_atomic_with_other_work_in_the_same_transaction(database: Database) -> None:
    # What Phase 1.1E relies on: its own rows and the claim commit together.
    context = Context(database)
    observation = _observation(context, "SYN-ATOMIC")

    with database.transaction() as session:
        use_cases.claim_in_transaction(session, observation)
        batch_id = uuid.uuid4()
        session.execute(
            text("INSERT INTO batches (id, factory_id, code) VALUES (:id, :factory, 'B-atomic')"),
            {"id": batch_id, "factory": context.factory_id},
        )

    assert _keys(database) == [("SYN-ATOMIC", observation.source_event_id)]
    assert batches.get_batch(database, batch_id).code == "B-atomic"


# --- unknown commit outcome --------------------------------------------------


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
    observation = _observation(context, "SYN-UNKNOWN")
    real_claim = use_cases.claim_in_transaction

    def claim_then_lose_the_connection(
        session: Session, obs: ScanObservation
    ) -> use_cases.RecordedObservation:
        recorded = real_claim(session, obs)
        # The COMMIT that follows is sent on a dead connection.
        _terminate_own_backend(database, session)
        return recorded

    monkeypatch.setattr(use_cases, "claim_in_transaction", claim_then_lose_the_connection)

    # Unknown, not "failed": the lookup found no receipt, which proves nothing.
    with pytest.raises(DatabaseCommitOutcomeUnknownError):
        use_cases.record_observation(database, observation)

    monkeypatch.setattr(use_cases, "claim_in_transaction", real_claim)
    # Reconciliation: the same event, the same ID. Here the server process died
    # before COMMIT, so this attempt is the one that records it.
    settled = use_cases.record_observation(database, observation)

    assert (settled.barcode_claim, settled.replayed) == (FIRST, False)
    assert _keys(database) == [("SYN-UNKNOWN", observation.source_event_id)]
    assert _count(database, "event_receipts") == 1
    assert database.engine.pool.checkedout() == 0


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
            from app.infrastructure.database import DatabaseUnavailableError

            raise DatabaseUnavailableError()
        return self._database.session()


def test_commit_that_succeeded_without_an_answer_is_reconciled_by_event_id(
    database: Database,
) -> None:
    context = Context(database)
    first = _observation(context, "SYN-LOST-ANSWER")
    duplicate = _observation(context, "SYN-LOST-ANSWER")

    recorded = use_cases.record_observation(_AnswerLost(database), first)  # type: ignore[arg-type]
    recorded_duplicate = use_cases.record_observation(
        _AnswerLost(database),  # type: ignore[arg-type]
        duplicate,
    )

    # The committed results, found by source_event_id; not an error, not a retry.
    assert recorded.barcode_claim is FIRST
    assert recorded_duplicate.barcode_claim is DUPLICATE
    assert _keys(database) == [("SYN-LOST-ANSWER", first.source_event_id)]
    assert _count(database, "event_receipts") == 2


def test_unsettled_unknown_outcome_never_becomes_a_duplicate_of_itself(
    database: Database,
) -> None:
    context = Context(database)
    observation = _observation(context, "SYN-UNSETTLED")

    # The commit happened, the answer was lost, and the lookup failed too.
    with pytest.raises(DatabaseCommitOutcomeUnknownError):
        use_cases.record_observation(
            _AnswerLost(database, lookups_fail=True),  # type: ignore[arg-type]
            observation,
        )

    # The caller sends the same event again: the original result, not DUPLICATE.
    settled = use_cases.record_observation(database, observation)

    assert (settled.barcode_claim, settled.replayed) == (FIRST, True)
    assert _count(database, "event_receipts") == 1
    # Had the caller invented a new ID instead, the scan would be a false duplicate.
    assert _record(context, "SYN-UNSETTLED").barcode_claim is DUPLICATE


# --- concurrency -------------------------------------------------------------


def test_concurrent_first_observations_yield_exactly_one_first_occurrence(
    database: Database,
) -> None:
    # STV2-SITE-BUG-001-d and DUP-CONCURRENT: different events, Products,
    # Batches and Factories, one new Barcode, all at once.
    contexts = [Context(database, "1"), Context(database, "2")]
    products = [contexts[0].product(f"PC{i}") for i in range(3)]
    batch_ids = [contexts[0].batch(f"BC{i}") for i in range(3)]
    observations = [
        _observation(contexts[0], "SYN-RACE", product_id=products[i % 3], batch_id=batch_ids[i % 3])
        for i in range(6)
    ] + [_observation(contexts[1], "SYN-RACE") for _ in range(2)]
    barrier = threading.Barrier(len(observations))

    def attempt(observation: ScanObservation) -> use_cases.RecordedObservation:
        barrier.wait(timeout=10)
        return use_cases.record_observation(database, observation)

    with ThreadPoolExecutor(max_workers=len(observations)) as pool:
        recorded = list(pool.map(attempt, observations))

    claims = sorted(r.barcode_claim.value for r in recorded)
    assert claims == ["DUPLICATE"] * 7 + ["FIRST_OCCURRENCE"]
    assert not any(r.replayed for r in recorded)
    winner = next(r for r in recorded if r.barcode_claim is FIRST)
    assert _keys(database) == [("SYN-RACE", winner.source_event_id)]
    assert _count(database, "event_receipts") == 8
    assert database.engine.pool.checkedout() == 0


def test_concurrent_submissions_of_one_event_record_it_once(database: Database) -> None:
    context = Context(database)
    observation = _observation(context, "SYN-SAME-EVENT")
    barrier = threading.Barrier(6)

    def attempt(_: int) -> use_cases.RecordedObservation:
        barrier.wait(timeout=10)
        return use_cases.record_observation(database, observation)

    with ThreadPoolExecutor(max_workers=6) as pool:
        recorded = list(pool.map(attempt, range(6)))

    # One recorded it; the others got that same result back. None is a duplicate.
    assert [r.barcode_claim for r in recorded] == [FIRST] * 6
    assert sorted(r.replayed for r in recorded) == [False] + [True] * 5
    assert len({r.recorded_at for r in recorded}) == 1
    assert _keys(database) == [("SYN-SAME-EVENT", observation.source_event_id)]
    assert _count(database, "event_receipts") == 1


def test_concurrent_conflicting_submissions_of_one_event_keep_one_content(
    database: Database,
) -> None:
    context = Context(database)
    event = uuid.uuid4()
    observations = [_observation(context, f"SYN-CONFLICT-{i}", event=event) for i in range(6)]
    barrier = threading.Barrier(6)

    def attempt(observation: ScanObservation) -> str:
        barrier.wait(timeout=10)
        try:
            return use_cases.record_observation(database, observation).barcode_claim.value
        except use_cases.IdempotencyConflictError:
            return "conflict"

    with ThreadPoolExecutor(max_workers=6) as pool:
        outcomes = list(pool.map(attempt, observations))

    assert sorted(outcomes) == ["FIRST_OCCURRENCE"] + ["conflict"] * 5
    # Exactly one key: the losers claimed nothing.
    keys = _keys(database)
    assert len(keys) == 1 and keys[0][1] == event
    assert keys[0][0] == observations[outcomes.index("FIRST_OCCURRENCE")].barcode
    assert _count(database, "event_receipts") == 1


def _hold_claim_open(
    database: Database,
    observation: ScanObservation,
    claimed: threading.Event,
    release: threading.Event,
    *,
    fail: bool,
) -> None:
    with database.transaction() as session:
        assert use_cases.claim_in_transaction(session, observation).barcode_claim is FIRST
        claimed.set()
        assert release.wait(timeout=20)
        if fail:
            raise RuntimeError("synthetic failure of the transaction that reached the key first")


@pytest.mark.parametrize(
    ("first_fails", "expected_claim"), [(True, FIRST), (False, DUPLICATE)]
)
def test_waiting_observation_follows_the_fate_of_the_transaction_ahead_of_it(
    database: Database, first_fails: bool, expected_claim: BarcodeClaim
) -> None:
    # DUP-CONCURRENT-ROLLBACK when the first fails; otherwise the plain race.
    context = Context(database)
    ahead = _observation(context, "SYN-WAIT")
    behind = _observation(context, "SYN-WAIT", batch_id=context.batch("B-wait"))
    claimed, release = threading.Event(), threading.Event()

    with ThreadPoolExecutor(max_workers=2) as pool:
        holder = pool.submit(
            _hold_claim_open, database, ahead, claimed, release, fail=first_fails
        )
        assert claimed.wait(timeout=10)
        waiter = pool.submit(use_cases.record_observation, database, behind)
        # The second transaction is really waiting on the uncommitted key.
        _wait_until_blocked(database)
        assert not waiter.done()
        release.set()

        recorded = waiter.result(timeout=20)
        if first_fails:
            with pytest.raises(RuntimeError, match="synthetic"):
                holder.result(timeout=20)
        else:
            holder.result(timeout=20)

    assert recorded.barcode_claim is expected_claim
    assert recorded.replayed is False
    owner = behind if first_fails else ahead
    assert _keys(database) == [("SYN-WAIT", owner.source_event_id)]
    assert _count(database, "event_receipts") == (1 if first_fails else 2)
    assert database.engine.pool.checkedout() == 0


def test_same_event_waits_for_the_transaction_ahead_and_never_duplicates_itself(
    database: Database,
) -> None:
    context = Context(database)
    observation = _observation(context, "SYN-WAIT-SAME")
    claimed, release = threading.Event(), threading.Event()

    with ThreadPoolExecutor(max_workers=2) as pool:
        holder = pool.submit(_hold_claim_open, database, observation, claimed, release, fail=False)
        assert claimed.wait(timeout=10)
        # A retry sent while the original is still uncommitted.
        waiter = pool.submit(use_cases.record_observation, database, observation)
        _wait_until_blocked(database)
        release.set()
        holder.result(timeout=20)
        recorded = waiter.result(timeout=20)

    assert (recorded.barcode_claim, recorded.replayed) == (FIRST, True)
    assert _count(database, "event_receipts") == 1


# --- permanence --------------------------------------------------------------


def test_nothing_outside_a_new_observation_changes_either_store(database: Database) -> None:
    # DUP-NO-REUSE, DUP-BATCH-CLOSE as far as a Batch change exists today. No
    # History switch exists yet either; when it does this must be repeated with it.
    assert TEST_DATABASE_URL is not None
    assert not any("history" in name for name in Settings.model_fields)
    context = Context(database)
    _record(context, "SYN-KEEP-1", score="10", count=1)
    _record(context, "SYN-KEEP-2")
    _record(context, "SYN-KEEP-1")
    _record(context, "")
    before = _snapshot(database)
    assert (len(before[0]), len(before[1])) == (2, 4)

    # New Batches, Products and profile versions; associations; a restart.
    new_batch = context.batch("B-next")
    new_product = context.product("P-next", score="60", count=5)
    batches.add_product_to_batch(database, batch_id=new_batch, product_id=new_product)
    _profile(database, context.product_id, "80", 30)
    restarted = Database(TEST_DATABASE_URL)
    try:
        assert _snapshot(restarted) == before
        # Still a duplicate in the new Batch, under the new Product, after the restart.
        again = use_cases.record_observation(
            restarted,
            _observation(context, "SYN-KEEP-1", product_id=new_product, batch_id=new_batch),
        )
    finally:
        restarted.dispose()

    assert again.barcode_claim is DUPLICATE
    after = _snapshot(database)
    # The keys are untouched; the receipts gained exactly the one new event.
    assert after[0] == before[0]
    assert [row for row in after[1] if row[0] != again.source_event_id] == before[1]


# --- over HTTP ---------------------------------------------------------------


@pytest.fixture
def api(database: Database, make_app: Callable[..., FastAPI]):  # type: ignore[no-untyped-def]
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
    }
    body.update(changes)
    return body


def test_http_first_duplicate_replay_and_conflict(api, database: Database) -> None:  # type: ignore[no-untyped-def]
    context = Context(database)
    first_body = _body(context, "SYN-HTTP-0001")

    first = api.post(OBSERVATIONS, json=first_body)
    replay = api.post(OBSERVATIONS, json=first_body)
    # The same measurement written as a decimal is the same content.
    replay_decimal = api.post(OBSERVATIONS, json={**first_body, "camera_score": 90.0})
    duplicate = api.post(OBSERVATIONS, json=_body(context, "SYN-HTTP-0001"))
    conflict = api.post(OBSERVATIONS, json={**first_body, "barcode": "SYN-HTTP-0002"})
    receipt = api.get(f"{OBSERVATIONS}/{first_body['source_event_id']}")

    assert (first.status_code, first.json()["barcode_claim"]) == (201, "FIRST_OCCURRENCE")
    assert first.json()["replayed"] is False
    assert replay.status_code == replay_decimal.status_code == 200
    assert replay.json() == replay_decimal.json() == {**first.json(), "replayed": True}
    assert (duplicate.status_code, duplicate.json()["barcode_claim"]) == (201, "DUPLICATE")
    assert conflict.status_code == 409
    assert conflict.json()["error_code"] == "idempotency_conflict"
    assert receipt.status_code == 200
    assert receipt.json() == replay.json()
    # The Barcode is never echoed back.
    for response in (first, replay, duplicate, conflict, receipt):
        assert "SYN-HTTP" not in response.text
    assert [barcode for barcode, _ in _keys(database)] == ["SYN-HTTP-0001"]
    assert _count(database, "event_receipts") == 2


def test_http_exact_text_empty_read_and_refusals(api, database: Database) -> None:  # type: ignore[no-untyped-def]
    context = Context(database)
    without_profile = configuration.create_product(
        database, factory_id=context.factory_id, code="P-none", name="Synthetic, no profile"
    ).id

    claims = [
        api.post(OBSERVATIONS, json=_body(context, barcode)).json()["barcode_claim"]
        for barcode in ("A1", "a1", " A1", "A1 ", "0A1", "é", "é", "😀" * 256, "", "", "A1")
    ]
    refusals = [
        api.post(OBSERVATIONS, json=_body(context, "x" * 257)),
        api.post(OBSERVATIONS, json=_body(context, "  ")),
        api.post(OBSERVATIONS, json=_body(context, "SYN-N", product_id=str(without_profile))),
        api.post(OBSERVATIONS, json=_body(context, "SYN-N", product_id=str(uuid.uuid4()))),
        api.post(OBSERVATIONS, json=_body(context, "SYN-N", batch_id=str(uuid.uuid4()))),
        api.get(f"{OBSERVATIONS}/{uuid.uuid4()}"),
    ]

    assert claims == ["FIRST_OCCURRENCE"] * 8 + ["NOT_APPLICABLE"] * 2 + ["DUPLICATE"]
    assert [response.status_code for response in refusals] == [422, 422, 409, 404, 404, 404]
    assert refusals[2].json()["error_code"] == "product_context_not_usable"
    assert _count(database, "global_barcodes") == 8
    assert _count(database, "event_receipts") == 11


def test_http_concurrent_first_observations(api, database: Database) -> None:  # type: ignore[no-untyped-def]
    context = Context(database)
    bodies = [_body(context, "SYN-HTTP-RACE") for _ in range(6)]

    with ThreadPoolExecutor(max_workers=6) as pool:
        responses = list(pool.map(lambda body: api.post(OBSERVATIONS, json=body), bodies))

    assert [response.status_code for response in responses] == [201] * 6
    claims = sorted(response.json()["barcode_claim"] for response in responses)
    assert claims == ["DUPLICATE"] * 5 + ["FIRST_OCCURRENCE"]
    assert _count(database, "global_barcodes") == 1


def test_http_routes_do_not_exist_unless_enabled(
    database: Database, make_app: Callable[..., FastAPI]
) -> None:
    context = Context(database)
    app = make_app(database_url=TEST_DATABASE_URL)

    with loopback_client(app) as client:
        response = client.post(OBSERVATIONS, json=_body(context, "SYN-OFF"))

    assert response.status_code == 404
    assert _snapshot(database) == ([], [])
