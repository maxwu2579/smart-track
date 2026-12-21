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
    * ``qr``: a code of the label: the first one of ``code_type`` (QR code by default; ``any`` = the first code
      found), its whole content or one parameter of the web address in it (``qr_key``, e.g. ``t``). Score 100 when
      read; when no such code is read, or it has no such parameter, a no-read;
    * ``both``: the digit row is the barcode.

    With ``qr`` and ``both`` every code in the picture is also sent as a field named by its type (QR, DataMatrix,
    Code128, EAN13..., QR_2 for a second QR code); the barcode's code only when a part of it is the barcode.
    A code not read changes nothing else (traceability only).

    ``dn_mask`` (e.g. ``S###########``) finds the label's DN number in the codes, and with ``dn_text`` also in the
    printed text when no code holds it; it is sent as the fields LabelDN and LabelDNFrom (the code's type, or Text).
    It is only recorded. The codes need no taught layout; the digit row does.
    """

    def __init__(self, mode: str = "ocr", layout: LabelLayout | None = None, qr_key: str = "",
                 code_type: str = "qr", dn_mask: str = "", dn_text: bool = False):
        from .codes import CODE_TYPES, mask_pattern, valid_mask
        from .qr import valid_key_name

        if mode not in READ_MODES:
            raise ValueError(f"read mode must be one of {', '.join(READ_MODES)}")
        if mode != "qr" and layout is None:
            raise ValueError("reading the digits needs a taught layout (--layout)")
        if not valid_key_name(qr_key):
            raise ValueError("the QR parameter name may use letters, digits, '_', '.' and '-' (32 at most)")
        if code_type not in CODE_TYPES:
            raise ValueError(f"the code type must be one of {', '.join(CODE_TYPES)}")
        if not valid_mask(dn_mask):
            raise ValueError("the DN mask may use letters, digits, '#', '@', '*', '_', '.', '/' and '-' (64 at most)")
        if dn_mask and mode == "ocr":
            raise ValueError("the DN is looked for in the codes: read qr or both")
        if dn_text and not dn_mask:
            raise ValueError("looking for the DN in the text needs its mask (--dn)")
        self.mode = mode
        self._qr_key = qr_key
        self._code_type = code_type
        self._dn = mask_pattern(dn_mask) if dn_mask else None
        self._dn_text = dn_text
        self._digits = DigitReader(layout) if mode != "qr" else None
        self._text_ocr = None

    def read(self, image: np.ndarray, extra: dict[str, str] | None = None) -> ReadReport:
        from .codes import DN_FIELD, DN_FROM_FIELD, MAX_CODES, decode_codes, field_names, find_dn, is_type, merge
        from .qr import line_value, qr_key

        start = time.perf_counter()
        extra = dict(extra or {})
        if self.mode == "ocr":
            return self._digits.read(image, extra)

        def main_of(found):
            return next((c for c in found if is_type(c, self._code_type)), None) if self.mode == "qr" else None

        def dn_of(found):
            for code in found:
                dn = find_dn(self._dn, [code.text])
                if dn:
                    return dn, code.name
            return None, ""

        codes = decode_codes(image)
        if not codes or (self.mode == "qr" and main_of(codes) is None) or (self._dn and dn_of(codes)[0] is None):
            codes = merge(codes, decode_codes(image, 2))
        codes = codes[:MAX_CODES]
        main = main_of(codes)
        whole = line_value(main.text) if main else ""
        key = line_value(qr_key(main.text, self._qr_key)) if main else ""
        for name, code in field_names([c for c in codes if not (c is main and key == whole)]):
            extra[name] = line_value(code.text)
        if self._dn:
            dn, source = dn_of(codes)
            if dn is None and self._dn_text:
                dn, source = find_dn(self._dn, self._text_lines(image)), "Text"
            if dn:
                extra[DN_FIELD], extra[DN_FROM_FIELD] = line_value(dn), source
        if self.mode == "qr":
            qr = self._code_type == "qr"
            if main is None:
                return ReadReport(ReadResult.no_read(extra), "", "qr_not_found" if qr else "code_not_found", _ms(start))
            if not key:
                return ReadReport(ReadResult.no_read(extra), main.text, "qr_key_missing" if qr else "code_key_missing",
                                  _ms(start))
            return ReadReport(ReadResult(key, 100.0, extra), main.text, "ok", _ms(start))
        report = self._digits.read(image, extra)
        return ReadReport(report.result, report.raw_text, report.reason, _ms(start))

    def _text_lines(self, image: np.ndarray) -> list[str]:
        """Every line of printed text in the picture (0.2 to 0.4 s): only to find the DN when no code holds it."""
        if self._digits is not None:
            engine = self._digits._ocr
        else:
            if self._text_ocr is None:
                from rapidocr_onnxruntime import RapidOCR  # slow import: only when the DN is looked for in the text

                self._text_ocr = RapidOCR()
            engine = self._text_ocr
        found, _ = engine(image)
        return [line[1] for line in (found or []) if line[1]]
