"""Stations and their credentials (same-machine production, revision 0009).

A station is a scanning workstation of one Factory. It calls the station API with
a bearer credential: 32 random bytes, URL-safe base64, behind a fixed prefix. The
backend stores only the SHA-256 digest of the whole credential. The secret is
high-entropy, so a plain digest is enough; it is never logged, printed or stored.

Stations are created, re-keyed, revoked and disabled by the management command
(app.ops.cli) only. The station API has no route that manages stations.
"""

import base64
import hashlib
import re
import secrets
import uuid
from collections.abc import Sequence
from dataclasses import dataclass
from datetime import datetime

from sqlalchemy import func, select, update
from sqlalchemy.exc import IntegrityError

from app.application.product_configuration import DuplicateCodeError, flush_new_code
from app.domain.product_configuration import validate_code, validate_name
from app.infrastructure.database import Database
from app.infrastructure.models import Factory, Station, StationCredential

TOKEN_PREFIX = "stv2s_"
_SECRET_BYTES = 32
# 32 bytes are 43 URL-safe base64 characters without padding.
_TOKEN = re.compile(r"stv2s_[A-Za-z0-9_-]{43}")


class StationError(Exception):
    """A management request on stations was refused. Fixed text, never a credential."""


class FactoryCodeNotFoundError(StationError):
    def __init__(self) -> None:
        super().__init__("No Factory has this code.")


class StationNotFoundError(StationError):
    def __init__(self) -> None:
        super().__init__("No station of this Factory has this code.")


class StationCodeTakenError(StationError):
    def __init__(self) -> None:
        super().__init__("This Factory already has a station with this code.")


class StationDisabledError(StationError):
    def __init__(self) -> None:
        super().__init__("The station is disabled; a disabled station gets no credential.")


@dataclass(frozen=True)
class StationContext:
    """Who is calling: the authenticated station and the Factory it is bound to."""

    station_id: uuid.UUID
    factory_id: uuid.UUID
    code: str


@dataclass(frozen=True)
class StationView:
    id: uuid.UUID
    factory_code: str
    code: str
    name: str
    created_at: datetime
    disabled_at: datetime | None
    has_active_credential: bool


def new_credential() -> str:
    secret = base64.urlsafe_b64encode(secrets.token_bytes(_SECRET_BYTES)).rstrip(b"=").decode("ascii")
    return TOKEN_PREFIX + secret


def is_well_formed(credential: str) -> bool:
    return isinstance(credential, str) and _TOKEN.fullmatch(credential) is not None


def digest(credential: str) -> str:
    return hashlib.sha256(credential.encode("ascii")).hexdigest()


def authenticate(database: Database, credential: str) -> StationContext | None:
    """The station of an active credential, or None. Never says why it was refused."""
    if not is_well_formed(credential):
        return None
    with database.session() as session:
        row = session.execute(
            select(Station.id, Station.factory_id, Station.code)
            .join(StationCredential, StationCredential.station_id == Station.id)
            .where(
                StationCredential.secret_sha256 == digest(credential),
                StationCredential.revoked_at.is_(None),
                Station.disabled_at.is_(None),
            )
        ).one_or_none()
    if row is None:
        return None
    return StationContext(station_id=row.id, factory_id=row.factory_id, code=row.code)


def _factory_id(session, factory_code: str) -> uuid.UUID:  # type: ignore[no-untyped-def]
    factory_id = session.scalars(
        select(Factory.id).where(Factory.code == validate_code(factory_code, "factory_code"))
    ).one_or_none()
    if factory_id is None:
        raise FactoryCodeNotFoundError()
    return factory_id


def _station(session, factory_code: str, code: str) -> Station:  # type: ignore[no-untyped-def]
    station = session.scalars(
        select(Station)
        .where(Station.factory_id == _factory_id(session, factory_code), Station.code == validate_code(code))
        .with_for_update()
    ).one_or_none()
    if station is None:
        raise StationNotFoundError()
    return station


def _issue(session, station: Station) -> str:  # type: ignore[no-untyped-def]
    session.execute(
        update(StationCredential)
        .where(StationCredential.station_id == station.id, StationCredential.revoked_at.is_(None))
        .values(revoked_at=func.now())
    )
    credential = new_credential()
    session.add(StationCredential(station_id=station.id, secret_sha256=digest(credential)))
    session.flush()
    return credential


def add_station(database: Database, *, factory_code: str, code: str, name: str) -> tuple[uuid.UUID, str]:
    """Creates a station of the Factory and its first credential. Returns (station ID, credential)."""
    station = Station(code=validate_code(code), name=validate_name(name))
    with database.transaction() as session:
        station.factory_id = _factory_id(session, factory_code)
        session.add(station)
        try:
            flush_new_code(session)
        except DuplicateCodeError:
            raise StationCodeTakenError() from None
        credential = _issue(session, station)
        station_id = station.id
    return station_id, credential


def issue_credential(database: Database, *, factory_code: str, code: str) -> str:
    """A new credential for an enabled station; every earlier one is revoked in the same transaction."""
    with database.transaction() as session:
        station = _station(session, factory_code, code)
        if station.disabled_at is not None:
            raise StationDisabledError()
        try:
            return _issue(session, station)
        except IntegrityError:  # a concurrent re-key of the same station: nothing is saved
            raise StationError("Another re-key of this station happened at the same time; run it again.") from None


def revoke(database: Database, *, factory_code: str, code: str, disable: bool) -> int:
    """Revokes every active credential of the station; optionally disables it. Returns how many were revoked."""
    with database.transaction() as session:
        station = _station(session, factory_code, code)
        revoked = session.execute(
            update(StationCredential)
            .where(StationCredential.station_id == station.id, StationCredential.revoked_at.is_(None))
            .values(revoked_at=func.now())
        ).rowcount
        if disable and station.disabled_at is None:
            station.disabled_at = func.now()
    return int(revoked or 0)


def list_stations(database: Database) -> Sequence[StationView]:
    active = (
        select(StationCredential.id)
        .where(StationCredential.station_id == Station.id, StationCredential.revoked_at.is_(None))
        .exists()
    )
    with database.session() as session:
        rows = session.execute(
            select(Station, Factory.code, active)
            .join(Factory, Factory.id == Station.factory_id)
            .order_by(Factory.code.collate("C"), Station.code.collate("C"))
        ).all()
    return [
        StationView(
            id=station.id,
            factory_code=factory_code,
            code=station.code,
            name=station.name,
            created_at=station.created_at,
            disabled_at=station.disabled_at,
            has_active_credential=bool(has_active),
        )
        for station, factory_code, has_active in rows
    ]
