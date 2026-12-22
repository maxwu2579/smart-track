"""Reads the label (its text row and its codes) and turns it into a result for Smart Track.

The reader never guesses: text with a character outside the allowed set, or
nothing found, is a no-read. A low but valid reading is sent with its low
Score; Smart Track's Minimum Score decides (LOW_SCORE is a RED).
"""

from __future__ import annotations

import logging
import re
import time
from dataclasses import dataclass, field

import cv2
import numpy as np

from .locate import LabelLayout, extract_digits
from .result_line import ReadResult

log = logging.getLogger(__name__)

DIGITS = "0123456789"
LETTERS = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"
CHAR_SETS = {"digits": DIGITS, "letters": LETTERS, "alnum": DIGITS + LETTERS}
MAX_TEXT_FIELDS = 4
CHECK_FIELD = "Check"
# Names a text field may not take: the core values and the fields the reader sends itself.
_RESERVED = {"ocr", "score", "count", "img", "check", "barcode", "labeldn", "labeldnfrom"}
_FIELD_NAME = re.compile(r"^[A-Za-z][A-Za-z0-9_-]{0,31}$")


@dataclass(frozen=True)
class ReadReport:
    result: ReadResult
    raw_text: str          # what the recogniser returned, before checks
    reason: str            # "ok", "anchor_not_found", "nothing_read", "bad_character", "check_failed"...
    milliseconds: float


def read_safely(reader, image: np.ndarray, extra: dict[str, str]) -> "ReadReport":
    """reader.read, but an error in reading one picture is that picture's no-read (Check says so), never the end of the reader."""
    try:
        return reader.read(image, extra)
    except Exception as error:  # one bad picture must not stop the line
        log.exception("Reading the picture failed")
        return ReadReport(ReadResult.no_read({**extra, "Check": f"FAIL: read error ({type(error).__name__})"}), "",
                          "read_failed", 0.0)


def join_dots(image: np.ndarray) -> np.ndarray:
    """Dot print (ink jet): the dots of each character grown into strokes, so they read as printed text."""
    gray = image if image.ndim == 2 else cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    dark_text = float(np.mean(gray)) >= 127  # the text is the smaller part: dark on a light label, or the reverse
    # 5 px: the dots of a 48 px high text row (the row the recogniser reads) join; 3 px leaves gaps
    kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (5, 5))
    joined = cv2.erode(gray, kernel) if dark_text else cv2.dilate(gray, kernel)
    joined = cv2.GaussianBlur(joined, (3, 3), 0)
    return cv2.cvtColor(joined, cv2.COLOR_GRAY2BGR)


class DigitReader:
    """The taught text row (digits by default): read, then checked against the allowed characters."""

    def __init__(self, layout: LabelLayout, allowed: str = DIGITS, dot_print: bool = False):
        from rapidocr_onnxruntime import RapidOCR  # slow import: only when a reader is made

        self._ocr = RapidOCR()
        self._layout = layout
        self._allowed = set(allowed)
        self._dot_print = dot_print

    def recognise(self, row: np.ndarray) -> tuple[str, float]:
        """Text and confidence (0-1) of an already cut-out, upright text row."""
        found, _ = self._ocr(row, use_det=False, use_cls=False)
        if not found:
            return "", 0.0
        text, confidence = found[0][0], float(found[0][1])
        return text.replace(" ", ""), confidence

    def read(self, image: np.ndarray, extra: dict[str, str] | None = None) -> ReadReport:
        start = time.perf_counter()
        row = extract_digits(image, self._layout)
        if row is None:
            return ReadReport(ReadResult.no_read(extra), "", "anchor_not_found", _ms(start))
        if self._dot_print:
            row = join_dots(row)
        text, confidence = self.recognise(row)
        if not text:
            return ReadReport(ReadResult.no_read(extra), "", "nothing_read", _ms(start))
        if any(c not in self._allowed for c in text):
            return ReadReport(ReadResult.no_read(extra), text, "bad_character", _ms(start))
        score = round(max(0.0, min(1.0, confidence)) * 100, 2)
        return ReadReport(ReadResult(text, score, dict(extra or {})), text, "ok", _ms(start))

    def text_lines(self, image: np.ndarray) -> list[str]:
        """Every line of printed text in the whole picture (0.2 to 0.4 s)."""
        found, _ = self._ocr(join_dots(image) if self._dot_print else image)
        return [line[1] for line in (found or []) if line[1]]


def _ms(start: float) -> float:
    return (time.perf_counter() - start) * 1000


READ_MODES = ("ocr", "qr", "both", "tools")
CHECK_ACTIONS = ("record", "reject")


def parse_text_field(spec: str) -> tuple[str, str]:
    """'Batch=#######' -> ('Batch', '#######'): a field found in the printed text by its mask."""
    from .codes import valid_mask

    name, sep, mask = spec.partition("=")
    name, mask = name.strip(), mask.strip()
    if not sep or not _FIELD_NAME.match(name) or name.lower() in _RESERVED or not mask or not valid_mask(mask):
        raise ValueError(f"a text field is NAME=MASK, e.g. Batch=####### (name: a letter, then letters, digits,"
                         f" '_' or '-', 32 at most; not one of the reader's own fields): {spec!r}")
    return name, mask


@dataclass(frozen=True)
class ReaderOptions:
    """What :class:`LabelReader` reads and checks besides its read mode (Settings › Camera › Camera reader)."""

    qr_key: str = ""
    code_type: str = "qr"
    dn_mask: str = ""
    dn_text: bool = False
    decoder: str = "balanced"
    timeout_ms: int = 0
    expect_codes: int = 0
    code_format: str = ""
    min_grade: int = 0
    on_fail: str = "record"
    ocr_chars: str = "digits"
    ocr_custom: str = ""
    dot_print: bool = False
    ocr_format: str = ""
    text_fields: tuple[str, ...] = field(default_factory=tuple)
    tools_file: str = ""


class LabelReader:
    """What is sent as the barcode (Settings › Camera › Read):

    * ``ocr``: the taught text row (as :class:`DigitReader`; digits by default, ``ocr_chars``);
    * ``qr``: a code of the label: the first one of ``code_type`` (QR code by default; ``any`` = the first code
      found), its whole content or one parameter of the web address in it (``qr_key``, e.g. ``t``). Score 100 when
      read; when no such code is read, or it has no such parameter, a no-read;
    * ``both``: the text row is the barcode.

    With ``qr`` and ``both`` every code in the picture is also sent as a field named by its type (QR, DataMatrix,
    Code128..., QR_2 for a second QR code), with ``<name>.Grade`` (print quality 0-4, an estimate) and
    ``<name>.Info`` (length, pixels per module, angle); the barcode's code only when a part of it is the barcode.

    ``dn_mask`` finds the label's DN number in the codes (and with ``dn_text`` in the printed text): LabelDN and
    LabelDNFrom, only recorded. ``text_fields`` (``Batch=#######``) are found in the printed text of the whole
    picture by their masks (0.2 to 0.4 s a picture).

    Checks, as the Pass decision of the SICK Nova tools: at least ``expect_codes`` codes, the barcode of the form
    ``code_format``, codes graded ``min_grade`` or better, the text row of the form ``ocr_format``, every text field
    found. When any is set the field Check says OK or FAIL and why; with ``on_fail="reject"`` a FAIL is a no-read
    that keeps what was read as the field Barcode.
    """

    def __init__(self, mode: str = "ocr", layout: LabelLayout | None = None, qr_key: str = "",
                 code_type: str = "qr", dn_mask: str = "", dn_text: bool = False, *,
                 options: ReaderOptions | None = None):
        from .codes import CODE_TYPES, DECODER_MODES, mask_pattern, valid_mask
        from .qr import valid_key_name

        o = options or ReaderOptions(qr_key=qr_key, code_type=code_type, dn_mask=dn_mask, dn_text=dn_text)
        if mode not in READ_MODES:
            raise ValueError(f"read mode must be one of {', '.join(READ_MODES)}")
        if mode in ("ocr", "both") and layout is None:
            raise ValueError("reading the text row needs a taught layout (--layout)")
        if (mode == "tools") != bool(o.tools_file):
            raise ValueError("--read tools goes with --tools FILE (the reading tools drawn in Smart Track)")
        if mode == "tools" and (o.dn_mask or o.expect_codes or o.code_format or o.ocr_format or o.text_fields
                                or o.qr_key or o.code_type != "qr"):
            raise ValueError("with --read tools each tool says what it reads and checks: only --decoder, --timeout-ms,"
                             " --min-grade and --on-fail apply")
        if not valid_key_name(o.qr_key):
            raise ValueError("the QR parameter name may use letters, digits, '_', '.' and '-' (32 at most)")
        if o.code_type not in CODE_TYPES:
            raise ValueError(f"the code type must be one of {', '.join(CODE_TYPES)}")
        if o.decoder not in DECODER_MODES:
            raise ValueError(f"the decoder mode must be one of {', '.join(DECODER_MODES)}")
        if o.on_fail not in CHECK_ACTIONS:
            raise ValueError(f"a failed check must be one of {', '.join(CHECK_ACTIONS)}")
        for name, mask in (("DN", o.dn_mask), ("barcode format", o.code_format), ("text format", o.ocr_format)):
            if not valid_mask(mask):
                raise ValueError(f"the {name} mask may use letters, digits, '#', '@', '*', '_', '.', '/', ':' and '-'"
                                 " (64 at most)")
        if not 0 <= o.timeout_ms <= 5000 or not 0 <= o.expect_codes <= 6 or not 0 <= o.min_grade <= 4:
            raise ValueError("timeout 0-5000 ms, expected codes 0-6, minimum grade 0-4")
        if mode == "ocr" and (o.dn_mask or o.expect_codes or o.code_format or o.min_grade):
            raise ValueError("the DN and the code checks need the codes: read qr or both")
        if o.code_format and mode != "qr":
            raise ValueError("the barcode format checks the code that is the barcode: read qr")
        if o.dn_text and not o.dn_mask:
            raise ValueError("looking for the DN in the text needs its mask (--dn)")
        if o.ocr_chars not in (*CHAR_SETS, "custom") or (o.ocr_chars == "custom" and not o.ocr_custom.strip()):
            raise ValueError("the text characters are digits, letters, alnum, or custom with the characters given")
        if o.ocr_format and mode in ("qr", "tools"):
            raise ValueError("the text format checks the text row: read ocr or both")
        if len(o.text_fields) > MAX_TEXT_FIELDS:
            raise ValueError(f"{MAX_TEXT_FIELDS} text fields at most")
        self._fields = [parse_text_field(spec) for spec in o.text_fields]
        if len({name.lower() for name, _ in self._fields}) != len(self._fields):
            raise ValueError("each text field needs its own name")

        self.mode = mode
        self._o = o
        self._dn = mask_pattern(o.dn_mask) if o.dn_mask else None
        self._field_patterns = [(name, mask_pattern(mask)) for name, mask in self._fields]
        self._checks = bool(o.expect_codes or o.code_format or o.min_grade or o.ocr_format or self._fields)
        allowed = o.ocr_custom.replace(" ", "") if o.ocr_chars == "custom" else CHAR_SETS[o.ocr_chars]
        self._digits = DigitReader(layout, allowed, o.dot_print) if mode in ("ocr", "both") else None
        self._text_ocr = None
        self.tools = None
        if mode == "tools":
            from pathlib import Path

            from .tools import load_tools

            self.tools = load_tools(Path(o.tools_file))
        if self._fields or o.dn_text or (self.tools and any(t.kind == "text" for t in self.tools.tools)):
            # Loaded now, not at the first bottle (loading and a first run take seconds).
            self._text_lines(np.full((64, 160, 3), 255, np.uint8))

    def read(self, image: np.ndarray, extra: dict[str, str] | None = None) -> ReadReport:
        from .codes import DN_FIELD, DN_FROM_FIELD, MAX_CODES, decode_all, field_names, find_dn, is_type, matches_mask
        from .qr import line_value, qr_key

        o = self._o
        start = time.perf_counter()
        extra = dict(extra or {})
        if self.mode == "tools":
            return self._read_tools(image, extra, start)
        lines: list[str] | None = None

        def text_lines() -> list[str]:
            nonlocal lines
            if lines is None:
                lines = self._text_lines(image)
            return lines

        problems: list[str] = []
        codes, main, key, whole = [], None, "", ""
        if self.mode != "ocr":
            def main_of(found):
                return next((c for c in found if is_type(c, o.code_type)), None) if self.mode == "qr" else None

            def dn_of(found):
                for code in found:
                    dn = find_dn(self._dn, [code.text])
                    if dn:
                        return dn, code.name
                return None, ""

            def wanted(found) -> bool:
                return bool(found) and not (self.mode == "qr" and main_of(found) is None) \
                    and not (self._dn and dn_of(found)[0] is None) and len(found) >= o.expect_codes

            codes = decode_all(image, o.decoder, wanted, o.timeout_ms)[:MAX_CODES]
            main = main_of(codes)
            whole = line_value(main.text) if main else ""
            key = line_value(qr_key(main.text, o.qr_key)) if main else ""
            for name, code in field_names([c for c in codes if not (c is main and key == whole)]):
                extra[name] = line_value(code.text)
            for name, code in field_names(codes):
                extra[f"{name}.Grade"] = str(code.grade)
                extra[f"{name}.Info"] = code.info
            if self._dn:
                dn, source = dn_of(codes)
                if dn is None and o.dn_text:
                    dn, source = find_dn(self._dn, text_lines()), "Text"
                if dn:
                    extra[DN_FIELD], extra[DN_FROM_FIELD] = line_value(dn), source
            if o.expect_codes and len(codes) < o.expect_codes:
                problems.append(f"{len(codes)} of {o.expect_codes} codes")
            if o.code_format and main and key and not matches_mask(o.code_format, key):
                problems.append("barcode format")
            if o.min_grade:
                graded = [main] if self.mode == "qr" and main else codes
                problems += [f"{n} grade {c.grade}" for n, c in field_names(graded) if c.grade < o.min_grade]
        for name, pattern in self._field_patterns:
            found = find_dn(pattern, text_lines())
            if found:
                extra[name] = line_value(found)
            else:
                problems.append(f"{name} not found")

        if self.mode == "qr":
            qr = o.code_type == "qr"
            if main is None:
                report = ReadReport(ReadResult.no_read(extra), "", "qr_not_found" if qr else "code_not_found", 0)
            elif not key:
                report = ReadReport(ReadResult.no_read(extra), main.text, "qr_key_missing" if qr else "code_key_missing", 0)
            else:
                report = ReadReport(ReadResult(key, 100.0, extra), main.text, "ok", 0)
        else:
            report = self._digits.read(image, extra)
            if o.ocr_format and report.reason == "ok" and not matches_mask(o.ocr_format, report.result.text):
                problems.append("text format")

        if self._checks:
            check = "OK" if not problems else line_value("FAIL: " + ", ".join(problems))
            result = report.result
            result = ReadResult(result.text, result.score, {**result.extra, CHECK_FIELD: check})
            if problems and o.on_fail == "reject" and not result.is_no_read:
                # A no-read, which keeps what was read as the field Barcode (History shows what was rejected).
                kept = {**result.extra, "Barcode": result.text}
                return ReadReport(ReadResult.no_read(kept), report.raw_text, "check_failed", _ms(start))
            report = ReadReport(result, report.raw_text, report.reason, 0)
        return ReadReport(report.result, report.raw_text, report.reason, _ms(start))

    def try_tools(self, image: np.ndarray) -> tuple[list, float]:
        """Each tool's result on this picture (the Reading tools editor's Try)."""
        from .tools import read_tools

        return read_tools(image, self.tools, self._ocr_engine(), self._o.decoder, self._o.timeout_ms, self._o.min_grade)

    def _read_tools(self, image: np.ndarray, extra: dict[str, str], start: float) -> ReadReport:
        from .qr import line_value
        from .tools import check_text

        results, _ = self.try_tools(image)
        for r in results:
            if r.value:
                extra[r.tool.name] = line_value(r.value)
            if r.grade is not None:
                extra[f"{r.tool.name}.Grade"] = str(r.grade)
                extra[f"{r.tool.name}.Info"] = r.info
        check = check_text(results)
        extra[CHECK_FIELD] = line_value(check)
        barcode = next(r for r in results if r.tool.barcode)
        value = line_value(barcode.value)
        if not value:
            return ReadReport(ReadResult.no_read(extra), "", "barcode_tool_not_read", _ms(start))
        if check != "OK" and self._o.on_fail == "reject":
            return ReadReport(ReadResult.no_read({**extra, "Barcode": value}), barcode.value, "check_failed", _ms(start))
        return ReadReport(ReadResult(value, barcode.score, extra), barcode.value, "ok", _ms(start))

    def _ocr_engine(self):
        if self._digits is not None:
            return self._digits._ocr
        if self._text_ocr is None:
            from rapidocr_onnxruntime import RapidOCR  # slow import: only when text is read

            self._text_ocr = RapidOCR()
        return self._text_ocr

    def _text_lines(self, image: np.ndarray) -> list[str]:
        """Every line of printed text in the picture (0.2 to 0.4 s): the DN and the text fields."""
        if self._digits is not None:
            return self._digits.text_lines(image)
        found, _ = self._ocr_engine()(join_dots(image) if self._o.dot_print else image)
        return [line[1] for line in (found or []) if line[1]]
