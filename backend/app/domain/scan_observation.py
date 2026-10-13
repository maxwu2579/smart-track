"""One synthetic scan observation: its values and its fingerprint. No HTTP, no SQL.

Phase 1.1D records whether an event was seen before and whether its Barcode is
the first occurrence in the database. It does not evaluate Camera Score, Camera
Count or format rules; those values are carried only because they are part of
what makes two submissions "the same content".

The Barcode is kept exactly as received: no trimming, no case conversion, no
Unicode normalization. Every rule here rejects; none corrects.

Not decided yet, and therefore not invented here (MVP requirements, section 15):
whether whitespace-only OCR is empty or a Barcode (P-09), and the range and type
of Camera Score and Camera Count (P-04, P-06).
"""

import hashlib
import json
import uuid
from dataclasses import dataclass
from decimal import Decimal
from enum import StrEnum

from app.domain.product_configuration import (
    InvalidConfigurationValueError,
    validate_min_camera_score,
)

# Counted in Unicode code points: the one count Python (len), PostgreSQL
# (char_length, UTF-8 database) and C# (EnumerateRunes) all agree on. Not UTF-8
# bytes and not UTF-16 code units.
BARCODE_MAX_LENGTH = 256

CAMERA_COUNT_MIN = 0
CAMERA_COUNT_MAX = 2_147_483_647

# Version of the fingerprint rule below. A change to the fields or to their
# canonical form needs a new version; stored fingerprints are never recomputed.
FINGERPRINT_VERSION = 1


class InvalidObservationValueError(InvalidConfigurationValueError):
    """An observation value was rejected. `field` names it; the value is never quoted."""


class BarcodeClaim(StrEnum):
    """What recording an event did to the global Barcode store. Not a scan result."""

    FIRST_OCCURRENCE = "FIRST_OCCURRENCE"
    DUPLICATE = "DUPLICATE"
    # Empty OCR: no key is involved.
    NOT_APPLICABLE = "NOT_APPLICABLE"


def validate_barcode(value: object, field: str = "barcode") -> str:
    """The OCR text of a complete camera result, returned unchanged.

    The empty string is valid: it is an empty read and occupies no key.
    """
    if not isinstance(value, str):
        raise InvalidObservationValueError(field, "must be text")
    if len(value) > BARCODE_MAX_LENGTH:
        raise InvalidObservationValueError(
            field, f"must be at most {BARCODE_MAX_LENGTH} Unicode characters long"
        )
    # Neither can be stored as PostgreSQL text: U+0000 is not allowed there, and
    # a lone surrogate is not a Unicode character and has no UTF-8 form.
    if "\x00" in value:
        raise InvalidObservationValueError(field, "must not contain the character U+0000")
    if any(0xD800 <= ord(char) <= 0xDFFF for char in value):
        raise InvalidObservationValueError(field, "must not contain unpaired surrogates")
    if value and value.isspace():
        # Refused rather than guessed: treating it as a Barcode would occupy a
        # permanent key, treating it as empty would be a rule nobody approved.
        raise InvalidObservationValueError(
            field,
            "whitespace-only text is not classified yet (pending decision P-09) and is not"
            " accepted",
        )
    return value


def validate_camera_score(value: object, field: str = "camera_score") -> Decimal:
    """A received Camera Score. Only how it may be written is limited, not its range."""
    try:
        return validate_min_camera_score(value, field)
    except InvalidConfigurationValueError as exc:
        raise InvalidObservationValueError(exc.field, exc.message) from None


def validate_camera_count(value: object, field: str = "camera_count") -> int:
    """A received Camera Count: the measurement itself, never the Barcode's length."""
    if isinstance(value, bool) or not isinstance(value, int):
        raise InvalidObservationValueError(field, "must be a whole number")
    if not CAMERA_COUNT_MIN <= value <= CAMERA_COUNT_MAX:
        raise InvalidObservationValueError(
            field, f"must be between {CAMERA_COUNT_MIN} and {CAMERA_COUNT_MAX}"
        )
    return value


def _validate_uuid(value: object, field: str) -> uuid.UUID:
    if not isinstance(value, uuid.UUID):
        raise InvalidObservationValueError(field, "must be a UUID")
    return value


@dataclass(frozen=True)
class ScanObservation:
    """A complete, valid, synthetic camera result with its supplied Product context.

    Build it with `ScanObservation.create`, which validates every value.
    """

    source_event_id: uuid.UUID
    product_id: uuid.UUID
    batch_id: uuid.UUID | None
    barcode: str
    camera_score: Decimal
    camera_count: int

    @classmethod
    def create(
        cls,
        *,
        source_event_id: object,
        product_id: object,
        batch_id: object,
        barcode: object,
        camera_score: object,
        camera_count: object,
    ) -> "ScanObservation":
        return cls(
            source_event_id=_validate_uuid(source_event_id, "source_event_id"),
            product_id=_validate_uuid(product_id, "product_id"),
            batch_id=None if batch_id is None else _validate_uuid(batch_id, "batch_id"),
            barcode=validate_barcode(barcode),
            camera_score=validate_camera_score(camera_score),
            camera_count=validate_camera_count(camera_count),
        )

    @property
    def has_barcode(self) -> bool:
        return self.barcode != ""

    def fingerprint(self) -> str:
        """SHA-256 of the meaningful content, as 64 lower-case hex digits (version 1).

        Everything that makes this observation what it is, except its event ID
        (the lookup key). Nothing about transport or the server is included, so
        a retry is never mistaken for different content.
        """
        canonical = json.dumps(
            self.canonical_content(), sort_keys=True, ensure_ascii=True, separators=(",", ":")
        )
        return hashlib.sha256(canonical.encode("ascii")).hexdigest()

    def canonical_content(self) -> dict[str, object]:
        """The meaningful content in its canonical form, as fingerprints digest it."""
        return {
            "barcode": self.barcode,
            "batch_id": None if self.batch_id is None else str(self.batch_id),
            "camera_count": self.camera_count,
            "camera_score": _canonical_decimal(self.camera_score),
            "product_id": str(self.product_id),
        }


def _canonical_decimal(value: Decimal) -> str:
    # By numeric value: 30, 30.0 and 3E+1 are one measurement and all give "30".
    if value == 0:
        return "0"
    return format(value.normalize(), "f")
