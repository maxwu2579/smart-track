"""Reads the digit row and turns it into a result for Smart Track.

The reader never guesses: text with a character outside the allowed set, or
nothing found, is a no-read. A low but valid reading is sent with its low
Score; Smart Track's Minimum Score decides (LOW_SCORE is a RED).
"""

from __future__ import annotations

import time
from dataclasses import dataclass

import numpy as np

from .locate import LabelLayout, extract_digits
from .result_line import ReadResult

DIGITS = "0123456789"


@dataclass(frozen=True)
class ReadReport:
    result: ReadResult
    raw_text: str          # what the recogniser returned, before checks
    reason: str            # "ok", "anchor_not_found", "nothing_read", "bad_character"
    milliseconds: float


class DigitReader:
    def __init__(self, layout: LabelLayout, allowed: str = DIGITS):
        from rapidocr_onnxruntime import RapidOCR  # slow import: only when a reader is made

        self._ocr = RapidOCR()
        self._layout = layout
        self._allowed = set(allowed)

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
        text, confidence = self.recognise(row)
        if not text:
            return ReadReport(ReadResult.no_read(extra), "", "nothing_read", _ms(start))
        if any(c not in self._allowed for c in text):
            return ReadReport(ReadResult.no_read(extra), text, "bad_character", _ms(start))
        score = round(max(0.0, min(1.0, confidence)) * 100, 2)
        return ReadReport(ReadResult(text, score, dict(extra or {})), text, "ok", _ms(start))


def _ms(start: float) -> float:
    return (time.perf_counter() - start) * 1000


READ_MODES = ("ocr", "qr", "both")


class LabelReader:
    """What is sent as the barcode (Settings › Camera › Read):

    * ``ocr``: the digit row (as :class:`DigitReader`);
    * ``qr``: the label's QR code: its whole content, or one parameter of the web address in it
      (``qr_key``, e.g. ``t``). Score 100 when read; when the QR code is not read, or has no such
      parameter, a no-read. When only a part is used, the whole content is also sent as the field QR;
    * ``both``: the digit row is the barcode, and the QR code's content is sent as the field QR
      (traceability: a QR code not read leaves the field out and changes nothing else).

    The QR code needs no taught layout; the digit row does.
    """

    def __init__(self, mode: str = "ocr", layout: LabelLayout | None = None, qr_key: str = ""):
        from .qr import valid_key_name

        if mode not in READ_MODES:
            raise ValueError(f"read mode must be one of {', '.join(READ_MODES)}")
        if mode != "qr" and layout is None:
            raise ValueError("reading the digits needs a taught layout (--layout)")
        if not valid_key_name(qr_key):
            raise ValueError("the QR parameter name may use letters, digits, '_', '.' and '-' (32 at most)")
        self.mode = mode
        self._qr_key = qr_key
        self._digits = DigitReader(layout) if mode != "qr" else None

    def read(self, image: np.ndarray, extra: dict[str, str] | None = None) -> ReadReport:
        from .qr import decode_qr, line_value, qr_key

        start = time.perf_counter()
        extra = dict(extra or {})
        content = decode_qr(image) if self.mode != "ocr" else None
        if self.mode == "qr":
            if content is None:
                return ReadReport(ReadResult.no_read(extra), "", "qr_not_found", _ms(start))
            whole = line_value(content)
            key = line_value(qr_key(content, self._qr_key))
            if key != whole:
                extra["QR"] = whole
            if not key:
                return ReadReport(ReadResult.no_read(extra), content, "qr_key_missing", _ms(start))
            return ReadReport(ReadResult(key, 100.0, extra), content, "ok", _ms(start))
        if content is not None:
            extra["QR"] = line_value(content)
        report = self._digits.read(image, extra)
        return ReadReport(report.result, report.raw_text, report.reason, _ms(start))
