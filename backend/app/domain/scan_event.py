"""A synthetic scan event and its evaluation (Phase 1.1E). No HTTP, no SQL.

The rules of MVP requirements section 4, as one pure function. They exist in the
backend only; no client repeats them.

Limits always come from the profile version of the scan's Product. There is no
built-in threshold or count here, not even 30.

Not decided, and therefore not evaluated: Barcode format rules (P-11), and
whether an abnormal Camera Score or Camera Count is a scan at all (P-06). Any
value that passed the technical input limits is compared as received.
"""

import hashlib
import json
from dataclasses import dataclass
from datetime import UTC, datetime
from decimal import Decimal
from enum import StrEnum

from app.domain.camera_fields import CameraField, CameraFieldIssue, validate_camera_fields
from app.domain.scan_observation import (
    BarcodeClaim,
    InvalidObservationValueError,
    ScanObservation,
)

# Version 1 is the Phase 1.1D observation. A scan event also carries its capture
# time, and its own version keeps the two kinds of event from ever being taken
# for a replay of each other.
SCAN_EVENT_FINGERPRINT_VERSION = 2
# Phase 1.1G-M1: an event that carries extra Camera fields or parser issues. An
# event without either keeps version 2 exactly, so earlier events and clients
# are unaffected; the two versions never replay each other.
SCAN_EVENT_WITH_CAMERA_FIELDS_FINGERPRINT_VERSION = 3


class ScanResult(StrEnum):
    PASS = "PASS"
    RED = "RED"
    NO_READ = "NO_READ"


class RedReason(StrEnum):
    DUPLICATE = "DUPLICATE"
    LOW_SCORE = "LOW_SCORE"
    COUNT_TOO_SHORT = "COUNT_TOO_SHORT"


class RejectState(StrEnum):
    """Dispatch state of a Reject Request. None of them means "physically rejected"."""

    PENDING = "PENDING"
    DISPATCHING = "DISPATCHING"
    # The adapter reported success: handed to the driver, nothing more.
    DISPATCHED = "DISPATCHED"
    DISPATCH_FAILED = "DISPATCH_FAILED"
    UNCERTAIN = "UNCERTAIN"


# What a client may report for an attempt it was authorised to make.
DISPATCH_OUTCOMES = frozenset(
    {RejectState.DISPATCHED, RejectState.DISPATCH_FAILED, RejectState.UNCERTAIN}
)


def validate_captured_at(value: object, field: str = "captured_at") -> datetime:
    """The capture time of an event. It must say which instant it is."""
    if not isinstance(value, datetime):
        raise InvalidObservationValueError(field, "must be a date and time")
    if value.tzinfo is None or value.utcoffset() is None:
        raise InvalidObservationValueError(field, "must include a UTC offset")
    return value


@dataclass(frozen=True)
class ScanEvent:
    """A complete, valid, synthetic camera result with its supplied test context."""

    observation: ScanObservation
    captured_at: datetime
    # Traceability only: never evaluated. Position order; empty when nothing was sent.
    camera_fields: tuple[CameraField, ...] = ()
    camera_field_issues: tuple[CameraFieldIssue, ...] = ()

    @classmethod
    def create(
        cls,
        *,
        captured_at: object,
        camera_fields: object = None,
        camera_field_issues: object = None,
        **observation: object,
    ) -> "ScanEvent":
        fields, issues = validate_camera_fields(camera_fields, camera_field_issues)
        return cls(
            observation=ScanObservation.create(**observation),  # type: ignore[arg-type]
            captured_at=validate_captured_at(captured_at),
            camera_fields=fields,
            camera_field_issues=issues,
        )

    @property
    def fingerprint_version(self) -> int:
        if self.camera_fields or self.camera_field_issues:
            return SCAN_EVENT_WITH_CAMERA_FIELDS_FINGERPRINT_VERSION
        return SCAN_EVENT_FINGERPRINT_VERSION

    def fingerprint(self) -> str:
        """SHA-256 of the meaningful content, as 64 lower-case hex digits.

        Version 2: the observation and the capture time. Version 3 adds the
        accepted extra fields and the issues, each as a list in position order
        (`[position, name, value]` and `[position, name or null, code]`); names
        and values exactly as received. Object members are sorted; list order is
        the position order, which the contract requires the sender to keep.
        """
        content: dict[str, object] = self.observation.canonical_content()
        # One instant has one form, whatever offset it was written with.
        content["captured_at"] = self.captured_at.astimezone(UTC).isoformat(timespec="microseconds")
        if self.fingerprint_version == SCAN_EVENT_WITH_CAMERA_FIELDS_FINGERPRINT_VERSION:
            content["camera_fields"] = [[f.position, f.name, f.value] for f in self.camera_fields]
            content["camera_field_issues"] = [
                [i.position, i.name, i.code.value] for i in self.camera_field_issues
            ]
        canonical = json.dumps(content, sort_keys=True, ensure_ascii=True, separators=(",", ":"))
        return hashlib.sha256(canonical.encode("ascii")).hexdigest()


@dataclass(frozen=True)
class ScanDecision:
    result: ScanResult
    # Every applicable reason, in the fixed order of RedReason. Empty unless RED.
    reasons: tuple[RedReason, ...]

    @property
    def needs_reject_request(self) -> bool:
        # A NO_READ is rejected too (owner decision 2026-12-15): a product without a
        # readable code must not pass. It still carries no reason.
        return self.result in (ScanResult.RED, ScanResult.NO_READ)


def evaluate(
    *,
    barcode_claim: BarcodeClaim,
    camera_score: Decimal,
    camera_count: int,
    min_camera_score: Decimal,
    expected_camera_count: int,
) -> ScanDecision:
    """Decides one scan from its measurements, its Product's limits and its Barcode claim.

    `barcode_claim` is what recording the event did to the global Barcode store:
    NOT_APPLICABLE for an empty read, otherwise first occurrence or duplicate.
    """
    # Fail closed: a missing limit is never replaced by a default.
    if not isinstance(min_camera_score, Decimal) or not min_camera_score.is_finite():
        raise ValueError("the minimum camera score of the profile is missing")
    if isinstance(expected_camera_count, bool) or not isinstance(expected_camera_count, int):
        raise ValueError("the expected camera count of the profile is missing")

    if barcode_claim is BarcodeClaim.NOT_APPLICABLE:
        # An empty read is exclusive: its Score and Count are not judged. It is
        # rejected without a reason (see ScanDecision.needs_reject_request).
        return ScanDecision(ScanResult.NO_READ, ())

    reasons = []
    if barcode_claim is BarcodeClaim.DUPLICATE:
        reasons.append(RedReason.DUPLICATE)
    if camera_score < min_camera_score:
        reasons.append(RedReason.LOW_SCORE)
    # The received Count, never the length of the Barcode.
    if camera_count < expected_camera_count:
        reasons.append(RedReason.COUNT_TOO_SHORT)
    return ScanDecision(ScanResult.RED if reasons else ScanResult.PASS, tuple(reasons))
