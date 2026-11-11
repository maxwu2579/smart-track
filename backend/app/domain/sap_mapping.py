"""Rules of a customer picklist CSV (SAP code -> DN number and customer) and of the carton barcode.

Pure functions, no I/O. A picklist is accepted whole or refused whole: the result is either every
valid row or one fixed error code with the line it was found on. Error codes never contain file
content, so they can be logged and written next to a refused file.
"""

import csv
import io
import re
import unicodedata
from dataclasses import dataclass

MAX_FILE_BYTES = 5 * 1024 * 1024
MAX_ROWS = 10_000
SAP_CODE_LENGTH = 6
DN_MAX_LENGTH = 64
CUSTOMER_MAX_LENGTH = 200
HEADER = ("SAP", "DN NUMBER", "CUSTOMER")

_SAP_CODE = re.compile(r"^[0-9]{6}$")
_FORBIDDEN_CATEGORIES = frozenset({"Cc", "Cf", "Cs", "Zl", "Zp"})


@dataclass(frozen=True)
class MappingRow:
    """One SAP code and what the picklist says about it."""

    sap_code: str
    dn_number: str
    customer: str


class PicklistError(ValueError):
    """The whole file is refused. `code` is a fixed identifier; `line` is 1-based, or None for the file."""

    def __init__(self, code: str, line: int | None = None) -> None:
        self.code = code
        self.line = line
        super().__init__(code if line is None else f"{code} (line {line})")


def is_sap_code(value: object) -> bool:
    """Six ASCII digits: a Product code, the first six digits of a carton barcode, a mapping key."""
    return isinstance(value, str) and _SAP_CODE.fullmatch(value) is not None


def clean_text(value: object, max_length: int) -> str | None:
    """The value trimmed and NFC-normalised, or None when it is empty, too long or holds a control character."""
    if not isinstance(value, str):
        return None
    text = unicodedata.normalize("NFC", value.strip())
    if not 1 <= len(text) <= max_length:
        return None
    if any(unicodedata.category(character) in _FORBIDDEN_CATEGORIES for character in text):
        return None
    return text


def parse_picklist(content: bytes) -> list[MappingRow]:
    """Parse a whole picklist file, or raise PicklistError.

    - UTF-8, with or without a BOM; at most MAX_FILE_BYTES and MAX_ROWS data rows.
    - The header is exactly SAP, DN NUMBER, CUSTOMER in that order (trimmed, case-insensitive).
    - Blank lines are skipped. SAP is six digits after trimming; DN is 1-64 and Customer 1-200
      characters after trimming; no control characters; values are NFC-normalised.
    - A SAP code repeated with identical values counts once; repeated with a different DN or
      customer, the whole file is refused.
    """
    if len(content) > MAX_FILE_BYTES:
        raise PicklistError("file_too_large")
    try:
        text = content.decode("utf-8-sig")
    except UnicodeDecodeError:
        raise PicklistError("not_utf8") from None
    if "\x00" in text:
        raise PicklistError("not_utf8")

    reader = csv.reader(io.StringIO(text, newline=""), strict=True)
    rows: dict[str, MappingRow] = {}
    header_seen = False
    data_rows = 0
    try:
        for record in reader:
            line = reader.line_num
            if not record or all(not cell.strip() for cell in record):
                continue
            if not header_seen:
                if tuple(cell.strip().upper() for cell in record) != HEADER:
                    raise PicklistError("bad_header", line)
                header_seen = True
                continue
            data_rows += 1
            if data_rows > MAX_ROWS:
                raise PicklistError("too_many_rows", line)
            if len(record) != len(HEADER):
                raise PicklistError("bad_column_count", line)
            sap_code = record[0].strip()
            if not is_sap_code(sap_code):
                raise PicklistError("bad_sap_code", line)
            dn_number = clean_text(record[1], DN_MAX_LENGTH)
            if dn_number is None:
                raise PicklistError("bad_dn_number", line)
            customer = clean_text(record[2], CUSTOMER_MAX_LENGTH)
            if customer is None:
                raise PicklistError("bad_customer", line)
            row = MappingRow(sap_code, dn_number, customer)
            earlier = rows.get(sap_code)
            if earlier is not None and earlier != row:
                raise PicklistError("conflicting_sap_code", line)
            rows[sap_code] = row
    except csv.Error:
        raise PicklistError("bad_csv", reader.line_num) from None
    if not header_seen:
        raise PicklistError("bad_header", 1)
    if not rows:
        raise PicklistError("no_rows")
    return list(rows.values())


# --- carton barcode ---------------------------------------------------------------------------

CARTON_BARCODE_LENGTH = 20


@dataclass(frozen=True)
class CartonBarcode:
    """The 20-digit carton barcode: SAP code (6), batch number (7), and 7 digits kept as they are."""

    sap_code: str
    batch_code: str
    extra: str


def parse_carton_barcode(value: str) -> CartonBarcode | None:
    """Split a 20-digit carton barcode, or None for anything else."""
    if len(value) != CARTON_BARCODE_LENGTH or not value.isascii() or not value.isdigit():
        return None
    return CartonBarcode(value[:6], value[6:13], value[13:])
