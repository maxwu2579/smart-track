"""Scan evaluation and the scan event fingerprint. No HTTP, no database."""

import inspect
import uuid
from datetime import UTC, datetime, timedelta, timezone
from decimal import Decimal

import pytest

from app.domain import scan_event as module
from app.domain.scan_event import (
    DISPATCH_OUTCOMES,
    SCAN_EVENT_FINGERPRINT_VERSION,
    RedReason,
    RejectState,
    ScanEvent,
    ScanResult,
    evaluate,
    validate_captured_at,
)
from app.domain.scan_observation import (
    FINGERPRINT_VERSION,
    BarcodeClaim,
    InvalidObservationValueError,
)

FIRST = BarcodeClaim.FIRST_OCCURRENCE
DUPLICATE = BarcodeClaim.DUPLICATE
EMPTY = BarcodeClaim.NOT_APPLICABLE

EVENT = uuid.UUID("00000000-0000-4000-8000-0000000000e1")
PRODUCT = uuid.UUID("00000000-0000-4000-8000-0000000000a1")
BATCH = uuid.UUID("00000000-0000-4000-8000-0000000000b1")
CAPTURED = datetime(2026, 1, 2, 3, 4, 5, 123456, tzinfo=UTC)


def decide(
    claim: BarcodeClaim = FIRST,
    score: str = "50",
    count: int = 12,
    minimum: str = "50",
    expected: int = 12,
) -> module.ScanDecision:
    return evaluate(
        barcode_claim=claim,
        camera_score=Decimal(score),
        camera_count=count,
        min_camera_score=Decimal(minimum),
        expected_camera_count=expected,
    )


def event(**changes: object) -> ScanEvent:
    values: dict[str, object] = {
        "source_event_id": EVENT,
        "product_id": PRODUCT,
        "batch_id": BATCH,
        "barcode": "SYN-0001",
        "camera_score": Decimal("90"),
        "camera_count": 12,
        "captured_at": CAPTURED,
    }
    values.update(changes)
    return ScanEvent.create(**values)


# --- evaluation --------------------------------------------------------------


def test_pass_when_score_and_count_equal_their_limits() -> None:
    decision = decide(score="50", count=12, minimum="50", expected=12)

    assert decision.result is ScanResult.PASS
    assert decision.reasons == ()
    assert not decision.needs_reject_request


@pytest.mark.parametrize(
    ("score", "minimum", "low"),
    [
        ("49.9999", "50", True),
        ("50", "50", False),
        ("50.0", "50", False),
        ("50.0001", "50", False),
        ("0", "0", False),
        ("-1", "0", True),
        ("29", "30", True),
        ("30", "30", False),
        ("31", "70", True),
        ("70", "70", False),
    ],
)
def test_low_score_is_strictly_below_the_products_minimum(
    score: str, minimum: str, low: bool
) -> None:
    decision = decide(score=score, minimum=minimum)

    assert (RedReason.LOW_SCORE in decision.reasons) is low
    assert decision.result is (ScanResult.RED if low else ScanResult.PASS)


@pytest.mark.parametrize(
    ("count", "expected", "short"),
    [(11, 12, True), (12, 12, False), (13, 12, False), (0, 1, True), (1, 1, False), (999, 12, False)],
)
def test_count_too_short_is_strictly_below_the_expected_count(
    count: int, expected: int, short: bool
) -> None:
    decision = decide(count=count, expected=expected)

    assert (RedReason.COUNT_TOO_SHORT in decision.reasons) is short
    # A Count above the Expected Count is not a reason of any kind.
    assert decision.result is (ScanResult.RED if short else ScanResult.PASS)


def test_each_reason_alone() -> None:
    assert decide(claim=DUPLICATE).reasons == (RedReason.DUPLICATE,)
    assert decide(score="49").reasons == (RedReason.LOW_SCORE,)
    assert decide(count=11).reasons == (RedReason.COUNT_TOO_SHORT,)


@pytest.mark.parametrize(
    ("claim", "score", "count", "reasons"),
    [
        (DUPLICATE, "49", 12, ("DUPLICATE", "LOW_SCORE")),
        (DUPLICATE, "50", 11, ("DUPLICATE", "COUNT_TOO_SHORT")),
        (FIRST, "49", 11, ("LOW_SCORE", "COUNT_TOO_SHORT")),
        (DUPLICATE, "49", 11, ("DUPLICATE", "LOW_SCORE", "COUNT_TOO_SHORT")),
    ],
)
def test_every_applicable_reason_is_kept_for_one_red_decision(
    claim: BarcodeClaim, score: str, count: int, reasons: tuple[str, ...]
) -> None:
    decision = decide(claim=claim, score=score, count=count)

    assert decision.result is ScanResult.RED
    assert tuple(reason.value for reason in decision.reasons) == reasons
    # One decision, so one logical Reject Request whatever the number of reasons.
    assert decision.needs_reject_request


@pytest.mark.parametrize(("score", "count"), [("90", 12), ("0", 0), ("-5", 0), ("49", 11)])
def test_empty_read_is_no_read_and_exclusive(score: str, count: int) -> None:
    decision = decide(claim=EMPTY, score=score, count=count)

    # Its Score and Count are not judged: no reason, but rejected all the same.
    assert decision.result is ScanResult.NO_READ
    assert decision.reasons == ()
    assert decision.needs_reject_request


def test_limits_are_the_ones_supplied_and_30_means_nothing() -> None:
    # The same measurement under two Products' limits.
    assert decide(score="40", minimum="30").result is ScanResult.PASS
    assert decide(score="40", minimum="50").result is ScanResult.RED
    assert decide(score="29", minimum="10").result is ScanResult.PASS
    assert decide(score="31", minimum="70").result is ScanResult.RED
    assert decide(count=8, expected=5).result is ScanResult.PASS
    assert decide(count=8, expected=20).result is ScanResult.RED
    # No limit is built into the rules.
    assert "30" not in inspect.getsource(evaluate)


@pytest.mark.parametrize(
    "limits",
    [
        {"min_camera_score": None},
        {"min_camera_score": 30},
        {"min_camera_score": Decimal("NaN")},
        {"expected_camera_count": None},
        {"expected_camera_count": True},
        {"expected_camera_count": Decimal("12")},
    ],
)
def test_missing_limit_stops_evaluation_instead_of_passing(limits: dict[str, object]) -> None:
    arguments: dict[str, object] = {
        "barcode_claim": FIRST,
        "camera_score": Decimal("99"),
        "camera_count": 99,
        "min_camera_score": Decimal("50"),
        "expected_camera_count": 12,
    }
    arguments.update(limits)

    with pytest.raises(ValueError, match="is missing"):
        evaluate(**arguments)  # type: ignore[arg-type]
    # Also for an empty read: a broken profile is never silently accepted.
    with pytest.raises(ValueError, match="is missing"):
        evaluate(**{**arguments, "barcode_claim": EMPTY})  # type: ignore[arg-type]


def test_evaluation_never_sees_the_barcode_text() -> None:
    # Neither its length (in place of the Count) nor its format can be judged.
    assert set(inspect.signature(evaluate).parameters) == {
        "barcode_claim",
        "camera_score",
        "camera_count",
        "min_camera_score",
        "expected_camera_count",
    }


def test_results_reasons_and_states_are_the_agreed_ones() -> None:
    assert [result.value for result in ScanResult] == ["PASS", "RED", "NO_READ"]
    assert [reason.value for reason in RedReason] == ["DUPLICATE", "LOW_SCORE", "COUNT_TOO_SHORT"]
    assert {state.value for state in RejectState} == {
        "PENDING",
        "DISPATCHING",
        "DISPATCHED",
        "DISPATCH_FAILED",
        "UNCERTAIN",
    }
    # No timing was decided, so nothing can expire; nothing claims a physical reject.
    assert DISPATCH_OUTCOMES == {
        RejectState.DISPATCHED,
        RejectState.DISPATCH_FAILED,
        RejectState.UNCERTAIN,
    }


# --- capture time ------------------------------------------------------------


@pytest.mark.parametrize("value", [datetime(2026, 1, 2, 3, 4, 5), "2026-01-02T03:04:05Z", None, 0])
def test_capture_time_must_be_an_instant(value: object) -> None:
    with pytest.raises(InvalidObservationValueError) as excinfo:
        validate_captured_at(value)
    assert excinfo.value.field == "captured_at"


def test_capture_time_with_an_offset_is_kept() -> None:
    local = datetime(2026, 1, 2, 11, 4, 5, tzinfo=timezone(timedelta(hours=8)))

    assert validate_captured_at(local) is local
    assert event(captured_at=local).captured_at == local


# --- fingerprint -------------------------------------------------------------


def test_scan_event_fingerprint_has_its_own_version() -> None:
    assert SCAN_EVENT_FINGERPRINT_VERSION == 2
    assert SCAN_EVENT_FINGERPRINT_VERSION != FINGERPRINT_VERSION
    # Same content, different rule: never equal to the observation's digest.
    assert event().fingerprint() != event().observation.fingerprint()
    assert len(event().fingerprint()) == 64


def test_fingerprint_is_stable_and_ignores_the_event_id() -> None:
    assert event().fingerprint() == event().fingerprint()
    assert event(source_event_id=uuid.uuid4()).fingerprint() == event().fingerprint()


@pytest.mark.parametrize(
    "changes",
    [
        {"barcode": "SYN-0002"},
        {"barcode": "syn-0001"},
        {"barcode": "SYN-0001 "},
        {"barcode": ""},
        {"product_id": uuid.UUID("00000000-0000-4000-8000-0000000000a2")},
        {"batch_id": uuid.UUID("00000000-0000-4000-8000-0000000000b2")},
        {"batch_id": None},
        {"camera_score": Decimal("89")},
        {"camera_count": 11},
        {"captured_at": CAPTURED + timedelta(microseconds=1)},
        {"captured_at": CAPTURED + timedelta(hours=8)},
    ],
)
def test_any_change_of_meaningful_content_changes_the_fingerprint(
    changes: dict[str, object],
) -> None:
    assert event(**changes).fingerprint() != event().fingerprint()


def test_one_instant_written_with_another_offset_is_the_same_content() -> None:
    same_instant = CAPTURED.astimezone(timezone(timedelta(hours=8)))
    assert same_instant.hour != CAPTURED.hour

    assert event(captured_at=same_instant).fingerprint() == event().fingerprint()
    assert event(camera_score=Decimal("90.00")).fingerprint() == event().fingerprint()


def test_observation_rules_still_apply_to_a_scan_event() -> None:
    for changes in ({"barcode": "x" * 257}, {"barcode": "  "}, {"camera_count": -1}):
        with pytest.raises(InvalidObservationValueError):
            event(**changes)
