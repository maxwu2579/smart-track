"""Every code in the picture (QR, Data Matrix, 1D barcodes...), the one used as the barcode, and the label's DN number.

The camera only takes the picture: zxing-cpp finds and decodes the codes (about 6 ms for a 640x480 picture).
The picture is decoded at its own size, and again at twice the size when the code wanted (or the DN) was not
found: a small code of a 640x480 picture has only 2-3 pixels per module.

The label's DN number (the SAP delivery note) is found with a mask the user gives, e.g. ``S###########``:
``#`` is a digit, ``@`` a letter, ``*`` any one character, anything else itself (letters in either case).
It is searched for in the codes first, and, when asked, in the printed text of the whole picture (slower:
0.2 to 0.4 s a picture). It is only recorded: it changes no result.
"""

from __future__ import annotations

import re
from dataclasses import dataclass

import cv2
import numpy as np

MAX_CODES = 8  # a result line holds 32 fields at most (Smart Track's limit)
DN_FIELD = "LabelDN"
DN_FROM_FIELD = "LabelDNFrom"

# The code types that can be the barcode, and the field names of the formats each one covers.
CODE_TYPES: dict[str, tuple[str, ...]] = {
    "qr": ("QR", "MicroQR", "rMQR"),
    "datamatrix": ("DataMatrix",),
    "code128": ("Code128",),
    "code39": ("Code39",),
    "ean13": ("EAN13",),
    "ean8": ("EAN8",),
    "upca": ("UPCA",),
    "itf": ("ITF", "ITF14"),
    "pdf417": ("PDF417", "CompactPDF417", "MicroPDF417"),
    "aztec": ("Aztec",),
    "any": (),
}

_FORMAT_NAMES = {"QR Code": "QR", "Micro QR Code": "MicroQR", "rMQR Code": "rMQR"}
_MASK = re.compile(r"^[A-Za-z0-9#@*_./-]{1,64}$")


@dataclass(frozen=True)
class Code:
    name: str   # the field name of its format: QR, DataMatrix, Code128, EAN13...
    text: str


def field_name(code_format: str) -> str:
    """'QR Code' -> 'QR', 'Data Matrix' -> 'DataMatrix', 'EAN-13' -> 'EAN13' (a valid Smart Track field name)."""
    name = _FORMAT_NAMES.get(code_format) or re.sub(r"[^A-Za-z0-9]", "", code_format)
    return name if name[:1].isalpha() else "Code" + name


def is_type(code: Code, code_type: str) -> bool:
    names = CODE_TYPES[code_type]
    return not names or code.name in names


def decode_codes(image: np.ndarray, scale: int = 1) -> list[Code]:
    """The codes zxing-cpp finds in the picture, in the order it finds them (empty ones left out)."""
    import zxingcpp  # imported here: a reader that only reads digits does not need it

    gray = image if image.ndim == 2 else cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    if scale != 1:
        gray = cv2.resize(gray, None, fx=scale, fy=scale, interpolation=cv2.INTER_CUBIC)
    found = zxingcpp.read_barcodes(gray, formats=zxingcpp.BarcodeFormat.AllReadable)
    return [Code(field_name(str(code.format)), code.text) for code in found if code.text]


def merge(first: list[Code], more: list[Code]) -> list[Code]:
    """Both lists, each code once."""
    seen = set(first)
    return first + [code for code in more if code not in seen and not seen.add(code)]


def valid_mask(mask: str) -> bool:
    """A DN mask ("" = no DN wanted): letters, digits, '#', '@', '*', '_', '.', '/', '-'; 64 characters at most."""
    return mask == "" or bool(_MASK.match(mask))


def mask_pattern(mask: str) -> re.Pattern[str]:
    """The mask as a search that does not start or end inside a longer run of letters and digits."""
    parts = {"#": "[0-9]", "@": "[A-Za-z]", "*": "."}
    body = "".join(parts.get(c, re.escape(c)) for c in mask)
    return re.compile(rf"(?<![A-Za-z0-9]){body}(?![A-Za-z0-9])", re.IGNORECASE)


def find_dn(pattern: re.Pattern[str], texts: list[str]) -> str | None:
    """The first match of the DN mask in these texts, as written or with its spaces taken out, or None."""
    for text in texts:
        found = pattern.search(text) or pattern.search(text.replace(" ", ""))
        if found:
            return found.group(0)
    return None


def field_names(codes: list[Code]) -> list[tuple[str, Code]]:
    """Each code with its field name: QR, QR_2, QR_3... when one type is found more than once."""
    counts: dict[str, int] = {}
    named = []
    for code in codes:
        counts[code.name] = counts.get(code.name, 0) + 1
        named.append((code.name if counts[code.name] == 1 else f"{code.name}_{counts[code.name]}", code))
    return named
