"""Extra Camera fields of a scan and the parser issues about them (Phase 1.1G-M1). No HTTP, no SQL.

The Windows client parses a synthetic Camera line such as
`OCR=THA7693649;Score=85;Count=10;SAP=00114503;Model=100 Plus`. `OCR`, `Score`
and `Count` become the existing core values. Every other `Name=Value` segment
is an *extra field*: traceability text that is stored as received and never
evaluated. A segment that cannot be used as a field is an *issue*: its position,
its name when that name is safe to keep, and a stable code — never its value.

The backend receives both lists already classified and checks that they keep
the contract below. A breach is a contract violation (422), not a business
outcome: this client never produces one (it converts anything doubtful into an
issue before sending).

Field identity is case-insensitive under a locale-independent ASCII fold:
`SAP`, `sap` and `Sap` are one field, and `I` always folds to `i` (never to a
dotless `ı`). The database applies the same fold under COLLATE "C".

Approved owner decisions (2026-10-14/15): D2 (an extra-field problem never turns
a valid core scan into a FAULT), D3 (duplicate names are ambiguous: no
occurrence is accepted), D4 (the name rule), D6 (History OFF keeps none of
this), D13 (no raw line is kept), D14 (the limits below).
"""

import re
import string
import unicodedata
from dataclasses import dataclass
from enum import StrEnum

from app.domain.scan_observation import InvalidObservationValueError

# D14.
MAX_FRAME_BYTES = 4096
MAX_FIELDS = 32
MAX_ISSUES = 32
MAX_VALUE_LENGTH = 256
MAX_NAME_LENGTH = 64
MAX_CATALOGUE_ENTRIES = 64
# A 4096-byte frame has at most 4097 segments (4096 separators). A smaller bound could
# refuse a valid scan whose field follows many empty segments, and so lose a RED.
MAX_POSITION = MAX_FRAME_BYTES + 1

# D4: ASCII letters, digits, "_", "." and "-", starting with a letter, 1 to 64 characters.
_NAME = re.compile(r"[A-Za-z][A-Za-z0-9_.\-]{0,63}", re.ASCII)

# The core names, exactly as the Camera sends them. Other spellings are reserved.
CORE_NAMES = ("OCR", "Score", "Count")

_ASCII_FOLD = str.maketrans(string.ascii_uppercase, string.ascii_lowercase)


def name_key(name: str) -> str:
    """The identity of a field name: A-Z replaced by a-z, nothing else changed.

    Not `str.lower()`: that is Unicode-aware. Valid names are ASCII, so the two
    agree on them, but this function does not depend on it.
    """
    return name.translate(_ASCII_FOLD)


CORE_KEYS = frozenset(name_key(name) for name in CORE_NAMES)


def is_valid_name(name: object) -> bool:
    return isinstance(name, str) and _NAME.fullmatch(name) is not None


class CameraFieldIssueCode(StrEnum):
    """Why a segment of a Camera line was not used as a field. Stable codes."""

    SEGMENT_EMPTY = "SEGMENT_EMPTY"
    SEGMENT_WITHOUT_SEPARATOR = "SEGMENT_WITHOUT_SEPARATOR"
    NAME_INVALID = "NAME_INVALID"
    NAME_RESERVED = "NAME_RESERVED"
    DUPLICATE_NAME = "DUPLICATE_NAME"
    VALUE_INVALID_ENCODING = "VALUE_INVALID_ENCODING"
    VALUE_INVALID_CHARACTER = "VALUE_INVALID_CHARACTER"
    VALUE_TOO_LONG = "VALUE_TOO_LONG"
    TOO_MANY_FIELDS = "TOO_MANY_FIELDS"
    ISSUES_TRUNCATED = "ISSUES_TRUNCATED"


# Codes whose segment had a valid name, which the issue then carries; the others never carry one.
_CODES_WITH_NAME = frozenset(
    {
        CameraFieldIssueCode.NAME_RESERVED,
        CameraFieldIssueCode.DUPLICATE_NAME,
        CameraFieldIssueCode.VALUE_INVALID_ENCODING,
        CameraFieldIssueCode.VALUE_INVALID_CHARACTER,
        CameraFieldIssueCode.VALUE_TOO_LONG,
        CameraFieldIssueCode.TOO_MANY_FIELDS,
    }
)


@dataclass(frozen=True)
class CameraField:
    """An accepted extra field: its segment position, its name as received and its text."""

    position: int
    name: str
    value: str


@dataclass(frozen=True)
class CameraFieldIssue:
    position: int
    name: str | None
    code: CameraFieldIssueCode


def value_problem(value: str) -> CameraFieldIssueCode | None:
    """Why a value cannot be kept as received, or None. The value itself is never reported."""
    for char in value:
        # Cc: U+0000-U+001F and U+007F-U+009F. A lone surrogate cannot be stored as UTF-8.
        if unicodedata.category(char) == "Cc" or 0xD800 <= ord(char) <= 0xDFFF:
            return CameraFieldIssueCode.VALUE_INVALID_CHARACTER
    if len(value) > MAX_VALUE_LENGTH:
        return CameraFieldIssueCode.VALUE_TOO_LONG
    return None


def _position(value: object, field: str) -> int:
    if isinstance(value, bool) or not isinstance(value, int) or not 1 <= value <= MAX_POSITION:
        raise InvalidObservationValueError(field, f"must be a whole number from 1 to {MAX_POSITION}")
    return value


def validate_camera_fields(
    fields: object, issues: object
) -> tuple[tuple[CameraField, ...], tuple[CameraFieldIssue, ...]]:
    """The two lists of a scan event, checked against the contract. Raises on any breach.

    None and an empty list mean the same thing: nothing was sent.
    """
    raw_fields = [] if fields is None else fields
    raw_issues = [] if issues is None else issues
    if not isinstance(raw_fields, list | tuple):
        raise InvalidObservationValueError("camera_fields", "must be a list")
    if not isinstance(raw_issues, list | tuple):
        raise InvalidObservationValueError("camera_field_issues", "must be a list")
    if len(raw_fields) > MAX_FIELDS:
        raise InvalidObservationValueError("camera_fields", f"must hold at most {MAX_FIELDS} items")
    if len(raw_issues) > MAX_ISSUES:
        raise InvalidObservationValueError("camera_field_issues", f"must hold at most {MAX_ISSUES} items")

    accepted: list[CameraField] = []
    keys: set[str] = set()
    for index, item in enumerate(raw_fields):
        path = f"camera_fields.{index}"
        position, name, value = _parts(item, path, ("position", "name", "value"))
        position = _position(position, f"{path}.position")
        if not is_valid_name(name):
            raise InvalidObservationValueError(f"{path}.name", "is not a valid field name")
        assert isinstance(name, str)
        key = name_key(name)
        if key in CORE_KEYS:
            raise InvalidObservationValueError(f"{path}.name", "is a core field name")
        if key in keys:
            raise InvalidObservationValueError(f"{path}.name", "is not unique ignoring case")
        if not isinstance(value, str):
            raise InvalidObservationValueError(f"{path}.value", "must be text")
        if value_problem(value) is not None:
            raise InvalidObservationValueError(
                f"{path}.value",
                f"must be at most {MAX_VALUE_LENGTH} characters without control characters",
            )
        keys.add(key)
        accepted.append(CameraField(position, name, value))

    reported: list[CameraFieldIssue] = []
    for index, item in enumerate(raw_issues):
        path = f"camera_field_issues.{index}"
        position, name, code = _parts(item, path, ("position", "name", "code"))
        position = _position(position, f"{path}.position")
        try:
            known = CameraFieldIssueCode(code) if isinstance(code, str) else None
        except ValueError:
            known = None
        if known is None:
            raise InvalidObservationValueError(f"{path}.code", "is not a known issue code")
        if known in _CODES_WITH_NAME:
            if not is_valid_name(name):
                raise InvalidObservationValueError(f"{path}.name", "must be a valid field name")
            assert isinstance(name, str)
            reserved = name_key(name) in CORE_KEYS
            if known is CameraFieldIssueCode.NAME_RESERVED:
                # Only another spelling of OCR, Score or Count is reserved; the exact
                # core names are the core itself and never an issue.
                if not reserved or name in CORE_NAMES:
                    raise InvalidObservationValueError(
                        f"{path}.name", "must be another spelling of a core field name for this code"
                    )
            elif reserved:
                # The parser reports any core-name spelling as NAME_RESERVED first
                # (design revision 3, section 3.4), so no other code can carry one.
                raise InvalidObservationValueError(f"{path}.name", "must not be a core field name for this code")
        elif name is not None:
            raise InvalidObservationValueError(f"{path}.name", "must be null for this code")
        if known is CameraFieldIssueCode.ISSUES_TRUNCATED and (
            index != len(raw_issues) - 1 or len(raw_issues) != MAX_ISSUES
        ):
            # The marker exists only when more issues than the limit were found:
            # it is then the last of exactly MAX_ISSUES entries.
            raise InvalidObservationValueError(
                f"{path}.code", f"may only be the last of exactly {MAX_ISSUES} issues"
            )
        reported.append(CameraFieldIssue(position, name, known))  # type: ignore[arg-type]

    _check_order(accepted, "camera_fields")
    _check_order(reported, "camera_field_issues")
    if {field.position for field in accepted} & {issue.position for issue in reported}:
        raise InvalidObservationValueError("camera_field_issues", "positions overlap camera_fields")
    duplicated = {
        name_key(issue.name)
        for issue in reported
        if issue.code is CameraFieldIssueCode.DUPLICATE_NAME and issue.name is not None
    }
    if duplicated & keys:
        # D3: an ambiguous name has no accepted occurrence.
        raise InvalidObservationValueError("camera_fields", "holds a name reported as duplicated")
    if any(issue.code is CameraFieldIssueCode.TOO_MANY_FIELDS for issue in reported) and len(
        accepted
    ) != MAX_FIELDS:
        raise InvalidObservationValueError(
            "camera_field_issues", f"reports too many fields while fewer than {MAX_FIELDS} are accepted"
        )
    return tuple(accepted), tuple(reported)


def _parts(item: object, path: str, names: tuple[str, str, str]) -> tuple[object, object, object]:
    if isinstance(item, CameraField | CameraFieldIssue):
        return tuple(getattr(item, name) for name in names)  # type: ignore[return-value]
    if not isinstance(item, dict) or set(item) != set(names):
        raise InvalidObservationValueError(path, f"must hold exactly {', '.join(names)}")
    return item[names[0]], item[names[1]], item[names[2]]


def _check_order(items: list[CameraField] | list[CameraFieldIssue], field: str) -> None:
    positions = [item.position for item in items]
    if any(later <= earlier for earlier, later in zip(positions, positions[1:], strict=False)):
        raise InvalidObservationValueError(field, "must be in strictly ascending position order")


def stored_fields(fields: tuple[CameraField, ...]) -> list[dict[str, object]]:
    """The JSON array stored with a History row, in position order."""
    return [{"position": f.position, "name": f.name, "value": f.value} for f in fields]


def stored_issues(issues: tuple[CameraFieldIssue, ...]) -> list[dict[str, object]]:
    return [{"position": i.position, "name": i.name, "code": i.code.value} for i in issues]
