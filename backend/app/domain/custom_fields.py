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
import re
import unicodedata

from app.domain.camera_fields import MAX_VALUE_LENGTH, name_key, value_problem
from app.domain.product_configuration import InvalidConfigurationValueError


class FieldScope(StrEnum):
    FACTORY = "FACTORY"
    PRODUCT = "PRODUCT"
    BATCH = "BATCH"


# D7: the most specific scope wins.
SCOPE_PRECEDENCE = {FieldScope.BATCH: 3, FieldScope.PRODUCT: 2, FieldScope.FACTORY: 1}

# Names a fixed field may not use, compared by their key (design revision 3, section 6.1):
# they would be confused with authoritative columns. Names with a space ("Camera Score")
# are already refused by the name rule.
RESERVED_FIXED_KEYS = frozenset(
    {"timestamp", "captured", "factory", "product", "batch", "barcode", "ocr", "score", "count", "result", "reasons"}
)


def validate_scope(value: object, field: str = "scope") -> FieldScope:
    if isinstance(value, str) and value in FieldScope.__members__:
        return FieldScope(value)
    raise InvalidConfigurationValueError(field, "must be FACTORY, PRODUCT or BATCH")


_FIXED_NAME = re.compile(r"[A-Za-z\u3400-\u4dbf\u4e00-\u9fff][A-Za-z0-9_.\-\u3400-\u4dbf\u4e00-\u9fff]{0,31}\Z")


def normalise_fixed_field_name(value: str) -> str:
    return unicodedata.normalize("NFC", value)


def is_valid_fixed_field_name(value: object) -> bool:
    return isinstance(value, str) and _FIXED_NAME.fullmatch(normalise_fixed_field_name(value)) is not None


def validate_fixed_name(value: object, field: str = "name") -> str:
    """Normalize the fixed name before checking syntax and reserved names."""
    if not is_valid_fixed_field_name(value):
        raise InvalidConfigurationValueError(
            field, "must be 1-32 characters, starting with a letter or Chinese character; only letters, digits, Chinese characters, '_', '.', '-' are allowed"
        )
    assert isinstance(value, str)
    normalized = normalise_fixed_field_name(value)
    if name_key(normalized) in RESERVED_FIXED_KEYS:
        raise InvalidConfigurationValueError(field, "is reserved for a scan column")
    return normalized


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
