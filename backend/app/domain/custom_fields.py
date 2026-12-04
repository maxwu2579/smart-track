"""Operator-defined fixed-value fields (Phase 1.1G-M2). No HTTP, no SQL.

A fixed field is a name and a text value that an operator attaches to a
Factory, a Product or a Batch. When a scan is recorded with History ON, the
backend resolves the fields that apply to the scan's Factory, Product and Batch
and stores them with the scan as an immutable snapshot. They are traceability
text only: they never take part in PASS/RED classification or in a Reject.

Owner decisions (approved): D7 the same logical name at several scopes resolves
Batch > Product > Factory; D8 Camera fields and fixed fields are separate
namespaces; D9 the Windows Console refuses edits while it runs production (not a
backend lock); D10 a snapshot is never rewritten; D16 NO_READ scans get a
snapshot too, and nothing is kept while History is OFF.

Fixed names use NFC and the locale-independent ASCII A-Z fold; Camera names use their own rule.
"""

from enum import StrEnum
import unicodedata

from app.domain.camera_fields import MAX_VALUE_LENGTH, value_problem
from app.domain.product_configuration import InvalidConfigurationValueError


class FieldScope(StrEnum):
    FACTORY = "FACTORY"
    PRODUCT = "PRODUCT"
    BATCH = "BATCH"


# D7: the most specific scope wins.
SCOPE_PRECEDENCE = {FieldScope.BATCH: 3, FieldScope.PRODUCT: 2, FieldScope.FACTORY: 1}

def validate_scope(value: object, field: str = "scope") -> FieldScope:
    if isinstance(value, str) and value in FieldScope.__members__:
        return FieldScope(value)
    raise InvalidConfigurationValueError(field, "must be FACTORY, PRODUCT or BATCH")


# A fixed field name (owner decision 2026-12-04, revision 0020): free text for the operator, 1 to 64 characters,
# without spaces at either end and without invisible characters (controls, format characters such as zero-width
# spaces, line separators). Spaces inside, digits first, symbols and Chinese punctuation are allowed. Two names that
# differ only in ASCII case are the same field (name_key). The name only labels the field: it is never parsed.
FIXED_NAME_MAX_LENGTH = 64
_INVISIBLE_CATEGORIES = frozenset({"Cc", "Cf", "Cs", "Co", "Cn", "Zl", "Zp"})


def normalise_fixed_field_name(value: str) -> str:
    return unicodedata.normalize("NFC", value)


def is_valid_fixed_field_name(value: object) -> bool:
    if not isinstance(value, str):
        return False
    name = normalise_fixed_field_name(value)
    return (
        1 <= len(name) <= FIXED_NAME_MAX_LENGTH
        and name == name.strip()
        and not any(unicodedata.category(character) in _INVISIBLE_CATEGORIES for character in name)
    )


def validate_fixed_name(value: object, field: str = "name") -> str:
    """The NFC fixed field name, after the name rule."""
    if not is_valid_fixed_field_name(value):
        raise InvalidConfigurationValueError(
            field, f"must be 1-{FIXED_NAME_MAX_LENGTH} characters, without spaces at either end or invisible characters"
        )
    assert isinstance(value, str)
    return normalise_fixed_field_name(value)


def validate_fixed_value(value: object, field: str = "value") -> str:
    """1 to 256 Unicode characters, kept exactly; no control characters. Never quoted in an error."""
    if not isinstance(value, str):
        raise InvalidConfigurationValueError(field, "must be text")
    if value == "":
        raise InvalidConfigurationValueError(field, "must not be empty (disable the field instead)")
    if value_problem(value) is not None:
        raise InvalidConfigurationValueError(
            field, f"must be at most {MAX_VALUE_LENGTH} characters without control characters"
        )
    return value
