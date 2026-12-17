"""The label's QR code: its content, and the part of it used as the barcode.

Decoded with zxing-cpp at the picture's size, then at twice the size (a QR code
of a 640x480 picture has only 2-3 pixels per module). On the In-Sight 2000
pictures of the 417017 labels this reads every QR code that is whole and free
of the light's reflection, in about 6 ms; the others are lost to the picture,
not to the decoder (the reflection of the camera's light on the QR code, or a
QR code cut by the picture's edge).
"""

from __future__ import annotations

import re
import urllib.parse

import cv2
import numpy as np

MAX_VALUE = 256  # Smart Track keeps a barcode, and a Camera field value, of at most 256 characters
_KEY = re.compile(r"^[A-Za-z0-9_.-]{1,32}$")
_CONTROL = re.compile(r"[\x00-\x1f\x7f]")


def decode_qr(image: np.ndarray) -> str | None:
    """The content of the first QR code found, or None."""
    import zxingcpp  # imported here: a reader that only reads digits does not need it

    gray = image if image.ndim == 2 else cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    for scale in (1, 2):
        picture = gray if scale == 1 else cv2.resize(gray, None, fx=scale, fy=scale, interpolation=cv2.INTER_CUBIC)
        found = zxingcpp.read_barcodes(picture, formats=zxingcpp.BarcodeFormat.QRCode)
        for code in found:
            if code.text:
                return code.text
    return None


def valid_key_name(name: str) -> bool:
    """A URL parameter name to take from the QR code ("" = the whole content)."""
    return name == "" or bool(_KEY.match(name))


def qr_key(content: str, parameter: str = "") -> str:
    """The part of the QR code's content used as the barcode: all of it, or one parameter of the web address it holds.

    ``http://member-tremella.com?tremellaglobal&t=c02553b046c3c5b0`` with ``t`` gives ``c02553b046c3c5b0``;
    "" when the parameter is not in it (a no-read: never a guess).
    """
    if not parameter:
        return content
    if "://" in content:
        query = urllib.parse.urlsplit(content).query
    else:
        query = content.partition("?")[2] if "?" in content else content  # "a=1&t=x": the parameters alone
    values = urllib.parse.parse_qs(query, keep_blank_values=True).get(parameter)
    return values[0] if values else ""


def line_value(text: str) -> str:
    """Text that fits in a result line: no ';' (it separates the fields), no control character, 256 characters at most."""
    text = _CONTROL.sub("", text.replace(";", "%3B"))
    return text[:MAX_VALUE]
