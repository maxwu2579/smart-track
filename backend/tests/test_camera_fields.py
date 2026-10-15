"""Extra Camera fields and parser issues: contract, identity and fingerprint (Phase 1.1G-M1).

No database. The PostgreSQL behaviour (persistence, replay, catalogue, collation)
is in test_camera_fields_integration.py. Synthetic data only.
"""

import json
import re
import uuid
from collections.abc import Callable, Iterator
from datetime import UTC, datetime
from decimal import Decimal
from pathlib import Path
from typing import Any

import pytest
from fastapi import FastAPI
from fastapi.testclient import TestClient

from app.application import scan_events
from app.config import REPO_ROOT
from app.domain.camera_fields import (
    CORE_KEYS,
    CORE_NAMES,
    MAX_FIELDS,
    MAX_ISSUES,
    CameraFieldIssueCode,
    is_valid_name,
    name_key,
    validate_camera_fields,
    value_problem,
)
from app.domain.scan_event import (
    SCAN_EVENT_FINGERPRINT_VERSION,
    SCAN_EVENT_WITH_CAMERA_FIELDS_FINGERPRINT_VERSION,
    ScanEvent,
)
from app.domain.scan_observation import InvalidObservationValueError
from tests.conftest import loopback_client
from tests.database_support import unreachable_database_url

VECTORS = json.loads((REPO_ROOT / "tests" / "shared" / "camera_field_vectors.json").read_text("utf-8"))
BACKEND = Path(__file__).resolve().parents[1]
CAPTURED = datetime(2026, 1, 2, 3, 4, 5, 123456, tzinfo=UTC)
PRODUCT = uuid.UUID("00000000-0000-4000-8000-0000000000a1")
BATCH = uuid.UUID("00000000-0000-4000-8000-0000000000b1")
EVENTS = "/api/v1/internal/fake/scan-events"

# The owner's example line: OCR=THA7693650;Score=92;Count=10;SAP=00114503;Batch=1113527;
# Model=100 Plus;batch=X;Flag;Note=a<BEL>b  (design revision 3, section 3.5).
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


def _text(vector: dict[str, Any], key: str) -> str:
    if "repeat" in vector:
        unit, count = vector["repeat"]
        return unit * count
    return vector[key]


def _event(fields: object = None, issues: object = None, **changes: object) -> ScanEvent:
    values: dict[str, object] = {
        "source_event_id": uuid.UUID("00000000-0000-4000-8000-0000000000e1"),
        "product_id": PRODUCT,
        "batch_id": BATCH,
        "barcode": "THA7693650",
        "camera_score": Decimal("92"),
        "camera_count": 10,
        "captured_at": CAPTURED,
        "camera_fields": fields,
        "camera_field_issues": issues,
    }
    values.update(changes)
    return ScanEvent.create(**values)


# --- shared vectors (L-06, Python side) ----------------------------------------


@pytest.mark.parametrize("vector", VECTORS["names"], ids=lambda v: repr(_text(v, "name"))[:30])
def test_field_name_rule_and_identity_follow_the_shared_vectors(vector: dict[str, Any]) -> None:
    name = _text(vector, "name")

    assert is_valid_name(name) is vector["valid"]
    if vector["valid"]:
        expected = vector.get("key", name.lower())
        assert name_key(name) == expected
        # Only A-Z changed: same length, and every other character as it was.
        assert len(name_key(name)) == len(name)


def test_ascii_fold_never_produces_a_dotless_i_and_changes_nothing_but_a_to_z() -> None:
    assert name_key("I") == "i"
    assert name_key("INDEX") == name_key("Index") == name_key("index") == "index"
    assert name_key("SAP") == name_key("sap") == name_key("Sap") == "sap"
    # Characters outside A-Z are left alone (they are refused by the name rule anyway).
    assert name_key("İÄı") == "İÄı"


@pytest.mark.parametrize("vector", VECTORS["core_names"], ids=lambda v: v["name"])
def test_core_names_are_exact_and_their_other_spellings_are_reserved(vector: dict[str, Any]) -> None:
    name = vector["name"]

    assert (name in CORE_NAMES) is vector["core"]
    assert (name_key(name) in CORE_KEYS and name not in CORE_NAMES) is vector["reserved"]


@pytest.mark.parametrize("vector", VECTORS["values"], ids=lambda v: repr(_text(v, "value"))[:24])
def test_value_rule_follows_the_shared_vectors(vector: dict[str, Any]) -> None:
    problem = value_problem(_text(vector, "value"))

    assert (problem.value if problem else None) == vector["problem"]


# --- the request contract --------------------------------------------------------


def test_the_example_lists_are_accepted_in_position_order() -> None:
    fields, issues = validate_camera_fields(FIELDS, ISSUES)

    assert [(f.position, f.name, f.value) for f in fields] == [(4, "SAP", "00114503"), (6, "Model", "100 Plus")]
    assert [(i.position, i.name, i.code) for i in issues] == [
        (5, "Batch", CameraFieldIssueCode.DUPLICATE_NAME),
        (7, "batch", CameraFieldIssueCode.DUPLICATE_NAME),
        (8, None, CameraFieldIssueCode.SEGMENT_WITHOUT_SEPARATOR),
        (9, "Note", CameraFieldIssueCode.VALUE_INVALID_CHARACTER),
    ]


@pytest.mark.parametrize("empty", [None, []])
def test_none_and_empty_lists_both_mean_nothing_was_sent(empty: object) -> None:
    assert validate_camera_fields(empty, empty) == ((), ())


def _field(position: int, name: str = "SAP", value: str = "1") -> dict[str, object]:
    return {"position": position, "name": name, "value": value}


def _issue(position: int, name: str | None = None, code: str = "SEGMENT_EMPTY") -> dict[str, object]:
    return {"position": position, "name": name, "code": code}


BREACHES: dict[str, tuple[object, object, str]] = {
    "fields not ascending": ([_field(5, "A"), _field(4, "B")], [], "camera_fields"),
    "same position twice": ([_field(4, "A"), _field(4, "B")], [], "camera_fields"),
    "issues not ascending": ([], [_issue(6), _issue(5)], "camera_field_issues"),
    "positions overlap": ([_field(4)], [_issue(4)], "camera_field_issues"),
    "position zero": ([_field(0)], [], "camera_fields.0.position"),
    "position too large": ([_field(4098)], [], "camera_fields.0.position"),
    "position not a number": ([{"position": "4", "name": "A", "value": "1"}], [], "camera_fields.0.position"),
    "position boolean": ([{"position": True, "name": "A", "value": "1"}], [], "camera_fields.0.position"),
    "invalid name": ([_field(4, "1SAP")], [], "camera_fields.0.name"),
    "name with space": ([_field(4, "S AP")], [], "camera_fields.0.name"),
    "core name": ([_field(4, "Score")], [], "camera_fields.0.name"),
    "core name in other case": ([_field(4, "ocr")], [], "camera_fields.0.name"),
    "duplicate ignoring case": ([_field(4, "SAP"), _field(5, "sap")], [], "camera_fields.1.name"),
    "control character": ([_field(4, value="a\u0007b")], [], "camera_fields.0.value"),
    "value too long": ([_field(4, value="x" * 257)], [], "camera_fields.0.value"),
    "value not text": ([{"position": 4, "name": "A", "value": 7}], [], "camera_fields.0.value"),
    "member missing": ([{"position": 4, "name": "A"}], [], "camera_fields.0"),
    "member extra": ([{"position": 4, "name": "A", "value": "1", "raw": "x"}], [], "camera_fields.0"),
    "unknown code": ([], [_issue(5, code="WHATEVER")], "camera_field_issues.0.code"),
    "code needs a name": ([], [_issue(5, None, "DUPLICATE_NAME")], "camera_field_issues.0.name"),
    "code forbids a name": ([], [_issue(5, "SAP", "NAME_INVALID")], "camera_field_issues.0.name"),
    "issue name invalid": ([], [_issue(5, "S AP", "VALUE_TOO_LONG")], "camera_field_issues.0.name"),
    "truncation not last": ([], [_issue(5, None, "ISSUES_TRUNCATED"), _issue(6)], "camera_field_issues.0.code"),
    "accepted name reported duplicated": (
        [_field(4, "SAP")], [_issue(5, "sap", "DUPLICATE_NAME")], "camera_fields",
    ),
    "too many fields with fewer accepted": (
        [_field(4)], [_issue(5, "Other", "TOO_MANY_FIELDS")], "camera_field_issues",
    ),
    "33 fields": ([_field(p, f"F{p}") for p in range(1, 34)], [], "camera_fields"),
    "33 issues": ([], [_issue(p) for p in range(1, 34)], "camera_field_issues"),
    # P1-2: semantically impossible issue metadata under the parser contract.
    "reserved code with an ordinary name": ([], [_issue(5, "SAP", "NAME_RESERVED")], "camera_field_issues.0.name"),
    "reserved code with the exact core name": ([], [_issue(5, "Score", "NAME_RESERVED")], "camera_field_issues.0.name"),
    "reserved code with exact OCR": ([], [_issue(5, "OCR", "NAME_RESERVED")], "camera_field_issues.0.name"),
    "duplicate code with a core spelling": ([], [_issue(5, "score", "DUPLICATE_NAME")], "camera_field_issues.0.name"),
    "value code with a core spelling": ([], [_issue(5, "COUNT", "VALUE_TOO_LONG")], "camera_field_issues.0.name"),
    "too-many code with a core spelling": (
        [_field(p, f"F{p}") for p in range(1, 33)], [_issue(40, "Ocr", "TOO_MANY_FIELDS")], "camera_field_issues.0.name",
    ),
    "truncation as the only issue": ([], [_issue(5, None, "ISSUES_TRUNCATED")], "camera_field_issues.0.code"),
    "truncation last of ten": (
        [], [*[_issue(p) for p in range(1, 10)], _issue(10, None, "ISSUES_TRUNCATED")], "camera_field_issues.9.code",
    ),
    "truncation last of 31": (
        [], [*[_issue(p) for p in range(1, 31)], _issue(31, None, "ISSUES_TRUNCATED")], "camera_field_issues.30.code",
    ),
    "truncation 31st of 32": (
        [], [*[_issue(p) for p in range(1, 31)], _issue(31, None, "ISSUES_TRUNCATED"), _issue(32)],
        "camera_field_issues.30.code",
    ),
    "truncation with a name": (
        [], [*[_issue(p) for p in range(1, 32)], _issue(40, "SAP", "ISSUES_TRUNCATED")], "camera_field_issues.31.name",
    ),
    "not a list": ({"position": 4}, [], "camera_fields"),
}


@pytest.mark.parametrize("case", list(BREACHES), ids=list(BREACHES))
def test_a_contract_breach_is_refused_naming_the_field_never_the_value(case: str) -> None:
    fields, issues, field = BREACHES[case]

    with pytest.raises(InvalidObservationValueError) as excinfo:
        validate_camera_fields(fields, issues)

    assert excinfo.value.field == field
    assert "00114503" not in str(excinfo.value) and "\u0007" not in excinfo.value.message


def test_the_limits_are_inclusive() -> None:
    fields = [_field(p, f"F{p}", "x" * 256) for p in range(1, MAX_FIELDS + 1)]
    issues = [_issue(p) for p in range(100, 100 + MAX_ISSUES - 1)] + [_issue(200, None, "ISSUES_TRUNCATED")]
    issues[0] = _issue(100, "Extra", "TOO_MANY_FIELDS")

    accepted, reported = validate_camera_fields(fields, issues)

    assert (len(accepted), len(reported)) == (32, 32)


# --- fingerprint v2 / v3 (replay contract) ------------------------------------


def test_an_event_without_lists_keeps_the_phase_1_1f_version_2_fingerprint_exactly() -> None:
    plain = ScanEvent.create(
        source_event_id=uuid.UUID("00000000-0000-4000-8000-0000000000e1"),
        product_id=PRODUCT,
        batch_id=BATCH,
        barcode="THA7693650",
        camera_score=Decimal("92"),
        camera_count=10,
        captured_at=CAPTURED,
    )

    for event in (_event(), _event([], []), _event(None, []), _event([], None)):
        assert event.fingerprint_version == SCAN_EVENT_FINGERPRINT_VERSION == 2
        assert event.fingerprint() == plain.fingerprint()


def test_an_event_with_fields_or_issues_uses_version_3() -> None:
    assert _event(FIELDS, ISSUES).fingerprint_version == SCAN_EVENT_WITH_CAMERA_FIELDS_FINGERPRINT_VERSION == 3
    assert _event(FIELDS, None).fingerprint_version == 3
    assert _event(None, [ISSUES[2]]).fingerprint_version == 3
    assert _event(FIELDS, ISSUES).fingerprint() != _event().fingerprint()


def test_the_version_3_fingerprint_is_the_canonical_content_digest() -> None:
    import hashlib

    content = {
        "barcode": "THA7693650",
        "batch_id": str(BATCH),
        "camera_count": 10,
        "camera_score": "92",
        "captured_at": "2026-01-02T03:04:05.123456+00:00",
        "product_id": str(PRODUCT),
        "camera_fields": [[4, "SAP", "00114503"], [6, "Model", "100 Plus"]],
        "camera_field_issues": [
            [5, "Batch", "DUPLICATE_NAME"],
            [7, "batch", "DUPLICATE_NAME"],
            [8, None, "SEGMENT_WITHOUT_SEPARATOR"],
            [9, "Note", "VALUE_INVALID_CHARACTER"],
        ],
    }
    canonical = json.dumps(content, sort_keys=True, ensure_ascii=True, separators=(",", ":"))

    assert _event(FIELDS, ISSUES).fingerprint() == hashlib.sha256(canonical.encode("ascii")).hexdigest()


def _changed(fields: list[dict[str, object]], issues: list[dict[str, object]]) -> str:
    return _event(fields, issues).fingerprint()


CHANGES: dict[str, tuple[list[dict[str, object]], list[dict[str, object]]]] = {
    "value": ([{**FIELDS[0], "value": "00114504"}, FIELDS[1]], ISSUES),
    "leading zero dropped": ([{**FIELDS[0], "value": "114503"}, FIELDS[1]], ISSUES),
    "name spelling": ([{**FIELDS[0], "name": "sap"}, FIELDS[1]], ISSUES),
    "position": ([{**FIELDS[0], "position": 3}, FIELDS[1]], ISSUES),
    "field removed": ([FIELDS[0]], ISSUES),
    "issue code": (FIELDS, [ISSUES[0], ISSUES[1], ISSUES[2], {**ISSUES[3], "code": "VALUE_TOO_LONG"}]),
    "issue name": (FIELDS, [ISSUES[0], {**ISSUES[1], "name": "BATCH"}, ISSUES[2], ISSUES[3]]),
    "issue removed": (FIELDS, ISSUES[:3]),
    "issue added": (FIELDS, [*ISSUES, {"position": 10, "name": None, "code": "SEGMENT_EMPTY"}]),
}


@pytest.mark.parametrize("change", list(CHANGES), ids=list(CHANGES))
def test_any_change_of_a_field_or_an_issue_changes_the_fingerprint(change: str) -> None:
    fields, issues = CHANGES[change]

    assert _changed(fields, issues) != _event(FIELDS, ISSUES).fingerprint()


def test_extra_fields_never_reach_the_observation_that_is_evaluated() -> None:
    event = _event(FIELDS, ISSUES)

    assert event.observation == _event().observation
    assert event.observation.canonical_content() == _event().observation.canonical_content()


# --- HTTP: 422 without echo, nothing processed --------------------------------


@pytest.fixture
def api(make_app: Callable[..., FastAPI], monkeypatch: pytest.MonkeyPatch) -> Iterator[TestClient]:
    def refuse(database: object, event: ScanEvent) -> None:
        raise AssertionError("a refused request must not reach the scan transaction")

    monkeypatch.setattr(scan_events, "process_scan_event", refuse)
    # A database is configured but nothing listens there: validation runs first.
    app = make_app(internal_fake_scan_enabled=True, database_url=unreachable_database_url())
    with loopback_client(app) as client:
        yield client


def _body(**changes: object) -> dict[str, object]:
    body: dict[str, object] = {
        "source_event_id": "00000000-0000-4000-8000-0000000000e1",
        "product_id": str(PRODUCT),
        "batch_id": str(BATCH),
        "barcode": "THA7693650",
        "camera_score": 92,
        "camera_count": 10,
        "captured_at": "2026-01-02T03:04:05.123456+00:00",
        "camera_fields": FIELDS,
        "camera_field_issues": ISSUES,
    }
    body.update(changes)
    return body


REFUSED_BODIES: dict[str, dict[str, object]] = {
    "fields not ascending": _body(camera_fields=[FIELDS[1], FIELDS[0]]),
    "positions overlap": _body(camera_field_issues=[{**ISSUES[0], "position": 4}]),
    "unknown code": _body(camera_field_issues=[{**ISSUES[0], "code": "SOMETHING_ELSE"}]),
    "33 fields": _body(
        camera_fields=[{"position": p, "name": f"F{p}", "value": "1"} for p in range(1, 34)],
        camera_field_issues=[],
    ),
    "control character in a value": _body(
        camera_fields=[{"position": 4, "name": "SAP", "value": "SECRET\u0007VALUE"}]
    ),
    "unknown member": _body(camera_fields=[{**FIELDS[0], "raw_line": "OCR=SECRET"}]),
    "issue without its name member": _body(camera_field_issues=[{"position": 8, "code": "SEGMENT_EMPTY"}]),
    "value not text": _body(camera_fields=[{"position": 4, "name": "SAP", "value": 114503}]),
}


@pytest.mark.parametrize("case", list(REFUSED_BODIES), ids=list(REFUSED_BODIES))
def test_a_contract_breach_is_422_without_echo_and_writes_nothing(api: TestClient, case: str) -> None:
    response = api.post(EVENTS, json=REFUSED_BODIES[case])

    assert response.status_code == 422
    assert "SECRET" not in response.text
    assert "00114503" not in response.text


# --- L-07: no locale-dependent case mapping on field names ---------------------

_SQL_CASE_MAPPING = re.compile(r"(?<![.\w])(lower|upper)\s*\(", re.IGNORECASE)


def test_every_sql_case_mapping_in_the_backend_is_applied_under_the_c_collation() -> None:
    offenders = []
    for path in [*(BACKEND / "app").rglob("*.py"), *(BACKEND / "migrations" / "versions").glob("*.py")]:
        for number, line in enumerate(path.read_text("utf-8").splitlines(), start=1):
            if _SQL_CASE_MAPPING.search(line) and 'COLLATE "C"' not in line and "COLLATE \\\"C\\\"" not in line:
                offenders.append(f"{path.name}:{number}")
            lowered = line.lower()
            if "ilike" in lowered or "~*" in line or "citext" in lowered:
                offenders.append(f"{path.name}:{number}")

    assert offenders == []


def test_field_name_code_uses_no_unicode_case_mapping() -> None:
    for module in ("app/domain/camera_fields.py", "app/application/scan_events.py"):
        source = (BACKEND / module).read_text("utf-8")
        code = "\n".join(line.split("#")[0] for line in source.splitlines())
        assert ".casefold(" not in code
        assert ".lower(" not in code.replace("str.lower()", "")


# --- P1-2: semantic issue metadata, accepted forms -------------------------------------------


@pytest.mark.parametrize("spelling", ["ocr", "Ocr", "oCR", "score", "SCORE", "Score".swapcase(), "count", "COUNT", "cOUNT"])
def test_name_reserved_accepts_every_other_spelling_of_a_core_name(spelling: str) -> None:
    _, issues = validate_camera_fields([], [_issue(5, spelling, "NAME_RESERVED")])

    assert issues[0].name == spelling


def test_the_truncation_marker_is_accepted_as_the_32nd_issue_only() -> None:
    issues = [*[_issue(p) for p in range(4, 35)], _issue(35, None, "ISSUES_TRUNCATED")]

    _, accepted = validate_camera_fields([_field(60, "SAP")], issues)

    assert len(accepted) == 32
    assert accepted[-1].code is CameraFieldIssueCode.ISSUES_TRUNCATED
    assert accepted[-1].position == 35


@pytest.mark.parametrize(
    ("issue", "field"),
    [
        (_issue(5, "SAP", "NAME_RESERVED"), "camera_field_issues.0.name"),
        (_issue(5, None, "ISSUES_TRUNCATED"), "camera_field_issues.0.code"),
    ],
)
def test_the_two_reported_examples_are_refused_over_http_without_echo(
    api: TestClient, issue: dict[str, object], field: str
) -> None:
    response = api.post(EVENTS, json=_body(camera_field_issues=[issue]))

    assert response.status_code == 422
    assert response.json()["details"][0]["field"] == f"body.{field}"
    assert "00114503" not in response.text
