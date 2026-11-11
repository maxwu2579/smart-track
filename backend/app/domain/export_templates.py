"""Export presentation only. Templates never affect scans or recorded snapshots."""

import unicodedata

from app.domain.camera_fields import is_valid_name, name_key
from app.domain.custom_fields import is_valid_fixed_field_name
from app.domain.product_configuration import InvalidConfigurationValueError

CORE_SOURCES = (
    "recorded_at", "captured_at", "factory", "product", "product_name", "batch", "barcode", "camera_score",
    "camera_count", "score_threshold", "expected_count", "profile_version", "result", "reasons", "reject_status", "operator", "event_id",
)
# The scan-time SAP snapshot (revision 0016), used by templates and automatic CSV exports.
SAP_SOURCES = ("sap_code", "dn_number", "customer", "carton_extra")
TEMPLATE_SOURCES = (*CORE_SOURCES, *SAP_SOURCES)
NUMERIC_SOURCES = frozenset({"camera_count", "expected_count", "profile_version"})


def label(value: object, field: str, maximum: int) -> str:
    if not isinstance(value, str):
        raise InvalidConfigurationValueError(field, "must be text")
    result = unicodedata.normalize("NFC", value)
    if not 1 <= len(result) <= maximum or result != result.strip() or any(unicodedata.category(c) in {"Cc", "Cs"} for c in result):
        raise InvalidConfigurationValueError(field, f"must be 1-{maximum} NFC characters, without controls or surrounding whitespace")
    return result


def source_problem(value: object) -> bool:
    if not isinstance(value, str):
        return True
    if value in TEMPLATE_SOURCES:
        return False
    kind, separator, field = value.partition(":")
    valid = is_valid_fixed_field_name(field) if kind == "fixed" else is_valid_name(field) if kind == "camera" else False
    return not separator or not valid or field != unicodedata.normalize("NFC", field) or name_key(field) != field


def validate_utc_offset_minutes(utc_offset_minutes: object) -> int:
    if type(utc_offset_minutes) is not int or not -720 <= utc_offset_minutes <= 840 or utc_offset_minutes % 15:
        raise InvalidConfigurationValueError("utc_offset_minutes", "must be -720 to 840, in multiples of 15")
    return utc_offset_minutes


def validate(name: object, utc_offset_minutes: object, file_format: object, columns: object) -> dict:
    title = label(name, "name", 64)
    if name_key(title) == "standard":
        raise InvalidConfigurationValueError("name", "Standard is reserved")
    validate_utc_offset_minutes(utc_offset_minutes)
    if file_format not in ("xlsx", "csv"):
        raise InvalidConfigurationValueError("file_format", "must be xlsx or csv")
    if not isinstance(columns, list) or not 1 <= len(columns) <= 64:
        raise InvalidConfigurationValueError("columns", "must contain 1-64 columns")
    headers: set[str] = set()
    normalized = []
    for column in columns:
        if not isinstance(column, dict) or set(column) != {"source", "header"} or source_problem(column["source"]):
            raise InvalidConfigurationValueError("columns.source", "must be a core key or a folded fixed/camera field name")
        header = label(column["header"], "columns.header", 128)
        if header in headers:
            raise InvalidConfigurationValueError("columns.header", "must not be repeated")
        headers.add(header)
        normalized.append({"source": column["source"], "header": header})
    return dict(name=title, name_key=name_key(title), utc_offset_minutes=utc_offset_minutes, file_format=file_format, columns=normalized)
