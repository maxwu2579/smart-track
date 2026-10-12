"""Rules for Factory, Product and Barcode Profile values. No HTTP, no SQL.

Every rule rejects; none corrects. A value is stored exactly as it was given or
not at all, and an error message never repeats the rejected value.

Not decided yet, and therefore not invented here (MVP requirements, section 15):
the range and numeric type of Camera Score (P-04), the content of the Barcode
format rules (P-11), and how a Product is identified beyond a code (P-32).
"""

import unicodedata
from collections.abc import Mapping
from decimal import Decimal
from typing import Any

CODE_MAX_LENGTH = 64
NAME_MAX_LENGTH = 200

# Limits on how a threshold may be written, not on what Camera Score can be.
MIN_CAMERA_SCORE_MAX_INTEGER_DIGITS = 8
MIN_CAMERA_SCORE_MAX_DECIMAL_PLACES = 4

EXPECTED_CAMERA_COUNT_MIN = 1
EXPECTED_CAMERA_COUNT_MAX = 2_147_483_647


class InvalidConfigurationValueError(ValueError):
    """A configuration value was rejected. `field` names it; the value is never quoted."""

    def __init__(self, field: str, message: str) -> None:
        super().__init__(f"{field}: {message}")
        self.field = field
        self.message = message


def _validate_text(value: object, field: str, max_length: int) -> str:
    if not isinstance(value, str):
        raise InvalidConfigurationValueError(field, "must be text")
    if not value.strip():
        raise InvalidConfigurationValueError(field, "must not be empty")
    if value != value.strip():
        raise InvalidConfigurationValueError(field, "must not start or end with whitespace")
    if len(value) > max_length:
        raise InvalidConfigurationValueError(field, f"must be at most {max_length} characters long")
    # Unicode category C: control, format, surrogate, private-use, unassigned.
    if any(unicodedata.category(char).startswith("C") for char in value):
        raise InvalidConfigurationValueError(field, "must not contain control characters")
    return value


def validate_code(value: object, field: str = "code") -> str:
    """A Factory or Product code. Compared exactly: case and leading zeros are kept."""
    return _validate_text(value, field, CODE_MAX_LENGTH)


def validate_name(value: object, field: str = "name") -> str:
    return _validate_text(value, field, NAME_MAX_LENGTH)


def validate_min_camera_score(value: object, field: str = "min_camera_score") -> Decimal:
    """The minimum Camera Score threshold of a profile version.

    Required and explicit: there is no default, not even 30. No range is
    enforced because the range of Camera Score is not confirmed (P-04).
    """
    if isinstance(value, bool) or not isinstance(value, Decimal):
        raise InvalidConfigurationValueError(field, "must be a decimal number")
    if not value.is_finite():
        raise InvalidConfigurationValueError(field, "must be a finite number")
    _, digits, exponent = value.as_tuple()
    assert isinstance(exponent, int)  # always true for a finite Decimal
    decimal_places = max(0, -exponent)
    integer_digits = max(0, len(digits) + exponent)
    if decimal_places > MIN_CAMERA_SCORE_MAX_DECIMAL_PLACES:
        raise InvalidConfigurationValueError(
            field, f"must have at most {MIN_CAMERA_SCORE_MAX_DECIMAL_PLACES} decimal places"
        )
    if integer_digits > MIN_CAMERA_SCORE_MAX_INTEGER_DIGITS:
        raise InvalidConfigurationValueError(
            field,
            f"must have at most {MIN_CAMERA_SCORE_MAX_INTEGER_DIGITS} digits before the decimal"
            " point",
        )
    return value


def validate_expected_camera_count(value: object, field: str = "expected_camera_count") -> int:
    """The Expected Camera Count of a profile version.

    Required and explicit: there is no default. Zero is refused because it
    would switch the Count check off without anyone having decided that.
    """
    if isinstance(value, bool) or not isinstance(value, int):
        raise InvalidConfigurationValueError(field, "must be a whole number")
    if not EXPECTED_CAMERA_COUNT_MIN <= value <= EXPECTED_CAMERA_COUNT_MAX:
        raise InvalidConfigurationValueError(
            field,
            f"must be between {EXPECTED_CAMERA_COUNT_MIN} and {EXPECTED_CAMERA_COUNT_MAX}",
        )
    return value


def validate_barcode_format(value: object, field: str = "barcode_format") -> dict[str, Any]:
    """The Barcode format configuration of a profile version.

    Its options are not specified yet (P-11). Until they are, the only accepted
    configuration is the empty object, meaning "no format rule is defined". A
    profile version is never changed afterwards, so accepting options nobody has
    defined would store rules that nothing can interpret later.
    """
    if not isinstance(value, Mapping):
        raise InvalidConfigurationValueError(field, "must be an object")
    if value:
        raise InvalidConfigurationValueError(
            field,
            "barcode format options are not defined yet; only an empty object is accepted",
        )
    return {}
