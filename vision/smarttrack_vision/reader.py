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
