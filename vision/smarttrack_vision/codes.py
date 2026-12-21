"""Every code in the picture (QR, Data Matrix, 1D barcodes...), its quality, the one used as the barcode, and masks.

The camera only takes the picture: zxing-cpp finds and decodes the codes (about 6 ms for a 640x480 picture).
How hard the reader tries is the decoder mode (as the SICK Nova code tools):

* ``fast``: the picture as it is, one pass;
* ``balanced`` (default): again at twice the size when a code wanted was not found (a small code of a 640x480
  picture has only 2-3 pixels per module);
* ``aggressive``: then also with the contrast raised, sharpened, denoised and with other thresholds, until the
  codes wanted are found or the timeout passes. A code found only this way is graded 2 at most.

Each code gets a print quality grade 0-4 (4 best, like SICK's CodeQuality). It is an estimate, not an ISO
15415/15416 verification (that needs a calibrated verifier): the lowest of the symbol contrast in the picture,
the unused error correction (2D codes) and how hard decoding had to try.

Masks (the label DN, a barcode or text format): ``#`` a digit, ``@`` a letter, ``*`` any one character, anything
else itself (letters in either case).
"""

from __future__ import annotations

import re
import time
from dataclasses import dataclass, field

import cv2
import numpy as np

MAX_CODES = 6  # a result line holds 32 fields at most (Smart Track's limit); each code sends 3
DN_FIELD = "LabelDN"
DN_FROM_FIELD = "LabelDNFrom"
DECODER_MODES = ("fast", "balanced", "aggressive")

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
_MASK = re.compile(r"^[A-Za-z0-9#@*_./:-]{1,64}$")


@dataclass(frozen=True)
class Code:
    name: str   # the field name of its format: QR, DataMatrix, Code128, EAN13...
    text: str
    grade: int = field(default=4, compare=False)          # 0-4, 4 best (an estimate, see the module text)
    module_px: float = field(default=0.0, compare=False)  # pixels per module (narrowest bar); 0 = not known
    rotation: int = field(default=0, compare=False)       # degrees

    @property
    def info(self) -> str:
        """'len 12, 2.9 px/module, 90 deg' for the result details."""
        parts = [f"len {len(self.text)}"]
        if self.module_px > 0:
            parts.append(f"{self.module_px:.1f} px/module")
        parts.append(f"{self.rotation} deg")
        return ", ".join(parts)


def field_name(code_format: str) -> str:
    """'QR Code' -> 'QR', 'Data Matrix' -> 'DataMatrix', 'EAN-13' -> 'EAN13' (a valid Smart Track field name)."""
    name = _FORMAT_NAMES.get(code_format) or re.sub(r"[^A-Za-z0-9]", "", code_format)
    return name if name[:1].isalpha() else "Code" + name


def is_type(code: Code, code_type: str) -> bool:
    names = CODE_TYPES[code_type]
    return not names or code.name in names


# --- decoding -------------------------------------------------------------------------------------------

def _gray(image: np.ndarray) -> np.ndarray:
    return image if image.ndim == 2 else cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)


def _enhance(gray: np.ndarray, how: str) -> np.ndarray:
    if how == "contrast":
        return cv2.createCLAHE(clipLimit=3.0, tileGridSize=(8, 8)).apply(gray)
    if how == "sharpen":
        blur = cv2.GaussianBlur(gray, (0, 0), 2.0)
        return cv2.addWeighted(gray, 1.8, blur, -0.8, 0)
    return gray


@dataclass(frozen=True)
class Pass:
    scale: int = 1
    enhance: str = ""
    binarizer: str = ""      # "" = zxing's default (LocalAverage)
    denoise: bool = False
    invert: bool = True
    cap: int = 4             # the best grade of a code found only by this pass


def passes(mode: str) -> list[Pass]:
    if mode == "fast":
        return [Pass(invert=False)]
    balanced = [Pass(), Pass(scale=2)]
    if mode == "balanced":
        return balanced
    return balanced + [Pass(enhance="contrast", cap=2), Pass(scale=2, enhance="sharpen", cap=2),
                       Pass(denoise=True, cap=2), Pass(binarizer="GlobalHistogram", cap=2),
                       Pass(scale=2, binarizer="FixedThreshold", cap=2)]


def decode_codes(image: np.ndarray, scale: int = 1, how: Pass | None = None) -> list[Code]:
    """The codes zxing-cpp finds in the picture, in the order it finds them (empty ones left out), graded."""
    import zxingcpp  # imported here: a reader that only reads digits does not need it

    how = how or Pass(scale=scale)
    gray = _gray(image)
    work = _enhance(gray, how.enhance)
    if how.scale != 1:
        work = cv2.resize(work, None, fx=how.scale, fy=how.scale, interpolation=cv2.INTER_CUBIC)
    options = {"formats": zxingcpp.BarcodeFormat.AllReadable, "try_invert": how.invert, "try_denoise": how.denoise}
    if how.binarizer:
        options["binarizer"] = getattr(zxingcpp.Binarizer, how.binarizer)
    found = zxingcpp.read_barcodes(work, **options)
    codes = []
    for code in found:
        if not code.text:
            continue
        corners = _corners(code.position, how.scale)
        name = field_name(str(code.format))
        module = _module_px(gray, corners, name, code.extra)
        grade = min(how.cap, _grade(gray, corners, code.extra))
        codes.append(Code(name, code.text, grade, module, int(code.rotation) % 360))
    return codes


def decode_all(image: np.ndarray, mode: str, wanted, timeout_ms: float = 0) -> list[Code]:
    """Decodes pass after pass (see :func:`passes`) while ``wanted(codes)`` is false; the timeout applies after the first."""
    start = time.perf_counter()
    codes: list[Code] = []
    for index, how in enumerate(passes(mode)):
        if index and (wanted(codes) or (timeout_ms and (time.perf_counter() - start) * 1000 >= timeout_ms)):
            break
        codes = merge(codes, decode_codes(image, how=how))
    return codes


def merge(first: list[Code], more: list[Code]) -> list[Code]:
    """Both lists, each code (type and content) once: the first finding is kept."""
    seen = set(first)
    return first + [code for code in more if code not in seen and not seen.add(code)]


# --- quality --------------------------------------------------------------------------------------------

def _corners(position, scale: int) -> np.ndarray:
    points = [position.top_left, position.top_right, position.bottom_right, position.bottom_left]
    return np.array([[p.x / scale, p.y / scale] for p in points], np.float32)


def contrast_grade(percent: float) -> int:
    """ISO 15415/15416 symbol contrast bands: A >= 70 %, B >= 55, C >= 40, D >= 20 (as 4..1), else 0."""
    return 4 if percent >= 70 else 3 if percent >= 55 else 2 if percent >= 40 else 1 if percent >= 20 else 0


def uec_grade(uec: float) -> int:
    """ISO 15415 unused error correction bands: A >= 0.62, B >= 0.50, C >= 0.37, D >= 0.25 (as 4..1), else 0."""
    return 4 if uec >= 0.62 else 3 if uec >= 0.50 else 2 if uec >= 0.37 else 1 if uec >= 0.25 else 0


def _grade(gray: np.ndarray, corners: np.ndarray, extra) -> int:
    mask = np.zeros(gray.shape, np.uint8)
    cv2.fillConvexPoly(mask, np.round(corners).astype(np.int32), 255)
    pixels = gray[mask > 0]
    grade = 4
    if pixels.size >= 50:
        low, high = np.percentile(pixels, (5, 95))
        grade = contrast_grade((high - low) / 255 * 100)
    if isinstance(extra, dict) and isinstance(extra.get("UEC"), (int, float)):
        grade = min(grade, uec_grade(float(extra["UEC"])))
    return grade


def _modules(name: str, extra) -> int:
    """The modules across a 2D code, from its version; 0 when not known."""
    version = str(extra.get("Version", "")) if isinstance(extra, dict) else ""
    if name == "QR" and version.isdigit():
        return 17 + 4 * int(version)
    if name == "DataMatrix" and "x" in version:
        size = version.split("x")[1]
        return int(size) if size.isdigit() else 0
    return 0


def _module_px(gray: np.ndarray, corners: np.ndarray, name: str, extra) -> float:
    """Pixels per module: a 2D code's side over its modules; for a 1D code the narrowest bar across its middle."""
    sides = [float(np.linalg.norm(corners[i] - corners[(i + 1) % 4])) for i in range(4)]
    modules = _modules(name, extra)
    if modules:
        return round(sum(sides) / 4 / modules, 1)
    left, right = (corners[0] + corners[3]) / 2, (corners[1] + corners[2]) / 2
    length = int(np.linalg.norm(right - left))
    if length < 20:
        return 0.0
    xs = np.linspace(left[0], right[0], length * 2)
    ys = np.linspace(left[1], right[1], length * 2)
    inside = (xs >= 0) & (xs < gray.shape[1] - 1) & (ys >= 0) & (ys < gray.shape[0] - 1)
    if inside.sum() < 20:
        return 0.0
    profile = gray[ys[inside].astype(int), xs[inside].astype(int)].astype(np.uint8).reshape(1, -1)
    _, dark = cv2.threshold(profile, 0, 1, cv2.THRESH_BINARY + cv2.THRESH_OTSU)
    edges = np.flatnonzero(np.diff(dark[0].astype(np.int8)))
    runs = np.diff(edges) / 2  # samples are half a pixel apart
    runs = runs[runs >= 0.75]
    return round(float(np.percentile(runs, 10)), 1) if runs.size >= 4 else 0.0


# --- masks ----------------------------------------------------------------------------------------------

def valid_mask(mask: str) -> bool:
    """A mask ("" = none): letters, digits, '#', '@', '*', '_', '.', '/', ':', '-'; 64 characters at most."""
    return mask == "" or bool(_MASK.match(mask))


def _mask_body(mask: str) -> str:
    parts = {"#": "[0-9]", "@": "[A-Za-z]", "*": "."}
    return "".join(parts.get(c, re.escape(c)) for c in mask)


def mask_pattern(mask: str) -> re.Pattern[str]:
    """The mask as a search that does not start or end inside a longer run of letters and digits."""
    return re.compile(rf"(?<![A-Za-z0-9]){_mask_body(mask)}(?![A-Za-z0-9])", re.IGNORECASE)


def matches_mask(mask: str, text: str) -> bool:
    """The whole text is of the mask's form."""
    return re.fullmatch(_mask_body(mask), text, re.IGNORECASE) is not None


def find_dn(pattern: re.Pattern[str], texts: list[str]) -> str | None:
    """The first match of the mask in these texts, as written or with its spaces taken out, or None."""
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

