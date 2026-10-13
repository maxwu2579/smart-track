"""Scan observation values and the event fingerprint. No HTTP, no database."""

import hashlib
import unicodedata
import uuid
from decimal import Decimal

import pytest

from app.domain.scan_observation import (
    BARCODE_MAX_LENGTH,
    FINGERPRINT_VERSION,
    BarcodeClaim,
    InvalidObservationValueError,
    ScanObservation,
    validate_barcode,
    validate_camera_count,
    validate_camera_score,
)

EVENT = uuid.UUID("00000000-0000-4000-8000-0000000000e1")
PRODUCT = uuid.UUID("00000000-0000-4000-8000-0000000000a1")
BATCH = uuid.UUID("00000000-0000-4000-8000-0000000000b1")

SYNTHETIC_INPUT = "SYNTHETIC_REJECTED_BARCODE_3c9e"


def observation(**changes: object) -> ScanObservation:
    values: dict[str, object] = {
        "source_event_id": EVENT,
        "product_id": PRODUCT,
        "batch_id": BATCH,
        "barcode": "SYN-0001",
        "camera_score": Decimal("90"),
        "camera_count": 12,
    }
    values.update(changes)
    return ScanObservation.create(**values)


# --- Barcode text: kept exactly, never corrected ----------------------------


@pytest.mark.parametrize(
    "barcode",
    [
        "A1",
        "abc",
        "ABC",
        "0012",
        " A1",
        "A1 ",
        "A 1",
        "A\t1",
        "\x1bA1",
        "=1+1",
        "é",
        "é",
        "Ａ１",
        "条码",
        "😀",
        "",
    ],
)
def test_barcode_is_returned_unchanged(barcode: str) -> None:
    assert validate_barcode(barcode) == barcode


def test_limit_is_256() -> None:
    assert BARCODE_MAX_LENGTH == 256


@pytest.mark.parametrize(
    "unit",
    [
        "x",  # 1 UTF-8 byte, 1 UTF-16 unit
        "é",  # 2 UTF-8 bytes
        "条",  # 3 UTF-8 bytes
        "😀",  # 4 UTF-8 bytes, 2 UTF-16 units: still one character
    ],
)
def test_length_is_counted_in_code_points(unit: str) -> None:
    at_limit = unit * BARCODE_MAX_LENGTH
    assert len(at_limit.encode("utf-8")) == BARCODE_MAX_LENGTH * len(unit.encode("utf-8"))

    assert validate_barcode(at_limit) == at_limit
    with pytest.raises(InvalidObservationValueError, match="at most 256 Unicode characters"):
        validate_barcode(at_limit + unit)
    with pytest.raises(InvalidObservationValueError):
        validate_barcode(at_limit + "x")


def test_combining_marks_count_as_characters_and_nothing_is_normalized() -> None:
    # 128 letters each followed by a combining accent: 256 code points, which
    # normalization would turn into 128.
    decomposed = "é" * 128
    assert len(unicodedata.normalize("NFC", decomposed)) == 128

    assert validate_barcode(decomposed) == decomposed
    with pytest.raises(InvalidObservationValueError):
        validate_barcode(decomposed + "́")


def test_utf16_length_is_not_the_limit() -> None:
    # 200 emoji are 400 UTF-16 code units and 800 UTF-8 bytes, and are accepted.
    assert validate_barcode("😀" * 200) == "😀" * 200


@pytest.mark.parametrize("value", [None, 12, 1.5, b"A1", ["A1"], True])
def test_barcode_must_be_text(value: object) -> None:
    with pytest.raises(InvalidObservationValueError, match="must be text"):
        validate_barcode(value)


@pytest.mark.parametrize("barcode", ["A\x00B", "\x00", "A\ud800", "\udfff"])
def test_text_that_cannot_be_stored_is_refused(barcode: str) -> None:
    with pytest.raises(InvalidObservationValueError):
        validate_barcode(barcode)


@pytest.mark.parametrize("barcode", [" ", "   ", "\t", "\n", "\r\n", " \t ", " ", "　"])
def test_whitespace_only_text_is_refused_as_undecided_not_classified(barcode: str) -> None:
    # P-09 is open: it is neither treated as an empty read nor as a Barcode.
    with pytest.raises(InvalidObservationValueError, match="P-09"):
        validate_barcode(barcode)


def test_rejected_barcode_is_never_quoted() -> None:
    for barcode in (SYNTHETIC_INPUT * 20, SYNTHETIC_INPUT + "\x00"):
        with pytest.raises(InvalidObservationValueError) as excinfo:
            validate_barcode(barcode)
        assert SYNTHETIC_INPUT not in str(excinfo.value)
        assert excinfo.value.field == "barcode"


# --- measurements: carried, not judged --------------------------------------


@pytest.mark.parametrize("score", ["0", "-5", "5", "29.9999", "30", "100", "99999999.9999"])
def test_any_finite_score_is_accepted_whatever_a_profile_would_say(score: str) -> None:
    assert validate_camera_score(Decimal(score)) == Decimal(score)


@pytest.mark.parametrize(
    "score", [Decimal("NaN"), Decimal("Infinity"), Decimal("1E+20"), Decimal("0.00001"), 30, "30"]
)
def test_unusable_score_is_refused(score: object) -> None:
    with pytest.raises(InvalidObservationValueError) as excinfo:
        validate_camera_score(score)
    assert excinfo.value.field == "camera_score"


@pytest.mark.parametrize("count", [0, 1, 11, 12, 13, 2_147_483_647])
def test_any_count_in_range_is_accepted(count: int) -> None:
    assert validate_camera_count(count) == count


@pytest.mark.parametrize("count", [-1, 2_147_483_648, 1.0, "12", None, True])
def test_unusable_count_is_refused(count: object) -> None:
    with pytest.raises(InvalidObservationValueError) as excinfo:
        validate_camera_count(count)
    assert excinfo.value.field == "camera_count"


def test_count_is_the_received_value_not_the_barcode_length() -> None:
    assert observation(barcode="ABCDEFGH", camera_count=3).camera_count == 3
    assert observation(barcode="AB", camera_count=40).camera_count == 40


@pytest.mark.parametrize("field", ["source_event_id", "product_id", "batch_id"])
def test_identifiers_must_be_uuids(field: str) -> None:
    with pytest.raises(InvalidObservationValueError) as excinfo:
        observation(**{field: "00000000-0000-4000-8000-000000000001"})
    assert excinfo.value.field == field


def test_product_is_required_and_batch_is_optional() -> None:
    assert observation(batch_id=None).batch_id is None
    with pytest.raises(InvalidObservationValueError):
        observation(product_id=None)


def test_empty_read_has_no_barcode() -> None:
    assert not observation(barcode="").has_barcode
    assert observation(barcode="0").has_barcode
    assert observation(barcode=" 0").has_barcode


# --- fingerprint ------------------------------------------------------------


def test_fingerprint_is_a_versioned_sha256_of_the_canonical_content() -> None:
    expected = hashlib.sha256(
        b'{"barcode":"SYN-0001","batch_id":"00000000-0000-4000-8000-0000000000b1",'
        b'"camera_count":12,"camera_score":"90",'
        b'"product_id":"00000000-0000-4000-8000-0000000000a1"}'
    ).hexdigest()

    assert FINGERPRINT_VERSION == 1
    assert observation().fingerprint() == expected


def test_fingerprint_is_stable_across_calls_and_instances() -> None:
    assert observation().fingerprint() == observation().fingerprint()
    assert len(observation().fingerprint()) == 64


def test_event_id_is_not_part_of_the_fingerprint() -> None:
    assert observation(source_event_id=uuid.uuid4()).fingerprint() == observation().fingerprint()


@pytest.mark.parametrize(
    "changes",
    [
        {"barcode": "SYN-0002"},
        {"barcode": "syn-0001"},
        {"barcode": "SYN-0001 "},
        {"barcode": " SYN-0001"},
        {"barcode": "SYN-00001"},
        {"barcode": ""},
        {"product_id": uuid.UUID("00000000-0000-4000-8000-0000000000a2")},
        {"batch_id": uuid.UUID("00000000-0000-4000-8000-0000000000b2")},
        {"batch_id": None},
        {"camera_score": Decimal("90.5")},
        {"camera_score": Decimal("9")},
        {"camera_count": 11},
        {"camera_count": 0},
    ],
)
def test_any_change_of_meaningful_content_changes_the_fingerprint(
    changes: dict[str, object],
) -> None:
    assert observation(**changes).fingerprint() != observation().fingerprint()


def test_unicode_representations_have_different_fingerprints() -> None:
    assert observation(barcode="é").fingerprint() != observation(barcode="é").fingerprint()


@pytest.mark.parametrize("score", ["90", "90.0", "90.0000", "9E+1", "0.9E+2"])
def test_one_measurement_written_differently_has_one_fingerprint(score: str) -> None:
    assert observation(camera_score=Decimal(score)).fingerprint() == observation().fingerprint()


def test_zero_scores_share_a_fingerprint() -> None:
    zero = observation(camera_score=Decimal("0")).fingerprint()
    assert observation(camera_score=Decimal("-0")).fingerprint() == zero
    assert observation(camera_score=Decimal("0.00")).fingerprint() == zero


def test_claim_values_are_not_scan_results() -> None:
    # Phase 1.1D reports what happened to the key, never PASS, RED or a reason.
    assert {claim.value for claim in BarcodeClaim} == {
        "FIRST_OCCURRENCE",
        "DUPLICATE",
        "NOT_APPLICABLE",
    }
