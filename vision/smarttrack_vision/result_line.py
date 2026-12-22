"""The result line Smart Track reads from a Camera (the SICK InspectorP611 format).

``OCR=<text>;Score=<decimal>;Count=<int>[;Name=Value...]`` followed by LF, the
contract parsed by ``CameraLineParser`` in SmartTrack.ClientCore. A no-read is
``OCR=;Score=0;Count=0``: an empty OCR, never a literal such as ``NoRead``
(a literal would be stored as a real barcode, see the Phase 2 camera adapter
notes, P-03).
"""

from __future__ import annotations

import re
from dataclasses import dataclass, field, replace

MAX_FRAME_BYTES = 4096
_NAME = re.compile(r"^[A-Za-z][A-Za-z0-9_.-]{0,63}$")
_CORE = {"ocr", "score", "count"}


@dataclass(frozen=True)
class ReadResult:
    """One camera result: the text read (empty for a no-read) and how sure the reader is."""

    text: str
    score: float
    extra: dict[str, str] = field(default_factory=dict)

    @property
    def is_no_read(self) -> bool:
        return self.text == ""

    @staticmethod
    def no_read(extra: dict[str, str] | None = None) -> "ReadResult":
        return ReadResult("", 0.0, dict(extra or {}))


def _check_value(name: str, value: str) -> None:
    if any(c in value for c in ";\r\n") or any(ord(c) < 32 or ord(c) == 127 for c in value):
        raise ValueError(f"{name}: the value cannot contain ';', a line break or a control character")


def format_line(result: ReadResult) -> bytes:
    """The bytes to send for one result, LF included."""
    _check_value("OCR", result.text)
    if result.is_no_read:
        score, count = "0", 0
    else:
        if not 0 <= result.score <= 100:
            raise ValueError("Score must be between 0 and 100")
        score = f"{result.score:.2f}".rstrip("0").rstrip(".")
        count = len(result.text)
    parts = [f"OCR={result.text}", f"Score={score}", f"Count={count}"]
    for name, value in result.extra.items():
        if not _NAME.match(name) or name.lower() in _CORE:
            raise ValueError(f"{name!r} is not a valid extra Camera field name")
        _check_value(name, value)
        parts.append(f"{name}={value}")
    line = (";".join(parts) + "\n").encode("utf-8")
    if len(line) - 1 > MAX_FRAME_BYTES:
        raise ValueError("the result line is longer than 4096 bytes")
    return line


SHORT_VALUE = 64


def safe_line(result: ReadResult) -> tuple[bytes, str]:
    """
    The line for this result, always one: a bottle must never go without a result. When it does not fit (longer than
    4096 bytes, as with many long codes), the extra fields .Info, then .Grade, are left out, then each extra value is
    cut to 64 characters; as a last resort it is sent as a no-read (with Img, Seq and why). Also says what was done
    ("" when the result was sent as it was).
    """
    try:
        return format_line(result), ""
    except ValueError as error:
        problem = str(error)
    extra = dict(result.extra)
    for suffix in (".Info", ".Grade"):
        extra = {name: value for name, value in extra.items() if not name.endswith(suffix)}
        try:
            return format_line(replace(result, extra=extra)), f"{problem}: the {suffix} fields left out"
        except ValueError:
            pass
    try:
        short = {name: value[:SHORT_VALUE] for name, value in extra.items()}
        return format_line(replace(result, extra=short)), f"{problem}: the extra values cut to {SHORT_VALUE} characters"
    except ValueError:
        pass
    kept = {name: value for name, value in result.extra.items() if name in ("Img", "Seq")}
    kept["Check"] = "FAIL: result not sendable"
    return format_line(ReadResult.no_read(kept)), f"{problem}: sent as a no-read"
