"""Use cases for Factory, Product and Barcode Profile configuration.

Records are only ever added. Nothing here updates or deletes a Factory, a
Product or a profile version: later scan records will refer to them.

Every function validates its input before it touches the database, and returns
ORM objects that are already detached from their session (read-only values).

Nothing here decides which Product a scan belongs to (P-28) or what happens to a
scan without a usable Product context (P-29). `get_current_barcode_profile`
raises when a Product has no profile; it never supplies a default.
"""

import uuid
from collections.abc import Mapping, Sequence
from decimal import Decimal
from typing import Any

from sqlalchemy import func, select
from sqlalchemy.exc import IntegrityError
from sqlalchemy.orm import Session

from app.domain.product_configuration import (
    validate_barcode_format,
    validate_code,
    validate_expected_camera_count,
    validate_min_camera_score,
    validate_name,
)
from app.infrastructure.database import Database
from app.infrastructure.models import BarcodeProfileVersion, Factory, Product

_UNIQUE_VIOLATION = "23505"


class ProductConfigurationError(Exception):
    """Base class. Messages are fixed text and safe to show."""


class FactoryNotFoundError(ProductConfigurationError):
    def __init__(self) -> None:
        super().__init__("The factory does not exist.")


class ProductNotFoundError(ProductConfigurationError):
    def __init__(self) -> None:
        super().__init__("The product does not exist.")


class BarcodeProfileVersionNotFoundError(ProductConfigurationError):
    def __init__(self) -> None:
        super().__init__("The barcode profile version does not exist.")


class BarcodeProfileNotConfiguredError(ProductConfigurationError):
    """The Product exists and has no profile version. There is no default profile."""

    def __init__(self) -> None:
        super().__init__("The product has no barcode profile.")


class DuplicateCodeError(ProductConfigurationError):
    def __init__(self) -> None:
        super().__init__("A record with this code already exists.")


def flush_new_code(session: Session) -> None:
    """Sends the pending INSERT; a unique violation becomes DuplicateCodeError."""
    try:
        session.flush()
    except IntegrityError as exc:
        if getattr(exc.orig, "sqlstate", None) == _UNIQUE_VIOLATION:
            raise DuplicateCodeError() from exc
        raise


# --- Factory ---------------------------------------------------------------


def create_factory(database: Database, *, code: str, name: str) -> Factory:
    factory = Factory(code=validate_code(code), name=validate_name(name))
    with database.transaction() as session:
        session.add(factory)
        flush_new_code(session)
    return factory


def list_factories(database: Database, *, factory_id: uuid.UUID | None = None) -> Sequence[Factory]:
    """Every Factory, or only the given one (a station sees its own Factory only)."""
    query = select(Factory).order_by(Factory.code.collate("C"))
    if factory_id is not None:
        query = query.where(Factory.id == factory_id)
    with database.session() as session:
        # Byte order, so the listing does not depend on the database locale.
        return session.scalars(query).all()


def get_factory(database: Database, factory_id: uuid.UUID) -> Factory:
    with database.session() as session:
        factory = session.get(Factory, factory_id)
    if factory is None:
        raise FactoryNotFoundError()
    return factory


# --- Product ---------------------------------------------------------------


def create_product(database: Database, *, factory_id: uuid.UUID, code: str, name: str) -> Product:
    product = Product(factory_id=factory_id, code=validate_code(code), name=validate_name(name))
    with database.transaction() as session:
        if session.get(Factory, factory_id) is None:
            raise FactoryNotFoundError()
        session.add(product)
        flush_new_code(session)
    return product


def list_products(database: Database, factory_id: uuid.UUID) -> Sequence[Product]:
    with database.session() as session:
        if session.get(Factory, factory_id) is None:
            raise FactoryNotFoundError()
        return session.scalars(
            select(Product)
            .where(Product.factory_id == factory_id)
            .order_by(Product.code.collate("C"))
        ).all()


def get_product(database: Database, product_id: uuid.UUID) -> Product:
    with database.session() as session:
        product = session.get(Product, product_id)
    if product is None:
        raise ProductNotFoundError()
    return product


# --- Barcode profile versions ----------------------------------------------


def create_barcode_profile_version(
    database: Database,
    *,
    product_id: uuid.UUID,
    min_camera_score: Decimal,
    expected_camera_count: int,
    barcode_format: Mapping[str, Any],
) -> BarcodeProfileVersion:
    """Adds the next version of a Product's profile; earlier versions are kept unchanged.

    All three settings are required. A missing one is an error, never a default.
    """
    version = BarcodeProfileVersion(
        product_id=product_id,
        min_camera_score=validate_min_camera_score(min_camera_score),
        expected_camera_count=validate_expected_camera_count(expected_camera_count),
        barcode_format=validate_barcode_format(barcode_format),
    )
    with database.transaction() as session:
        # The row lock makes concurrent creations for one Product queue up, so
        # each sees the previous one's number. The unique constraint on
        # (product_id, version_number) remains the guarantee.
        locked = session.execute(
            select(Product.id).where(Product.id == product_id).with_for_update()
        ).scalar_one_or_none()
        if locked is None:
            raise ProductNotFoundError()
        latest = session.execute(
            select(func.max(BarcodeProfileVersion.version_number)).where(
                BarcodeProfileVersion.product_id == product_id
            )
        ).scalar_one()
        version.version_number = (latest or 0) + 1
        session.add(version)
        session.flush()
    return version


def _require_product(session: Session, product_id: uuid.UUID) -> None:
    if session.get(Product, product_id) is None:
        raise ProductNotFoundError()


def list_barcode_profile_versions(
    database: Database, product_id: uuid.UUID
) -> Sequence[BarcodeProfileVersion]:
    with database.session() as session:
        _require_product(session, product_id)
        return session.scalars(
            select(BarcodeProfileVersion)
            .where(BarcodeProfileVersion.product_id == product_id)
            .order_by(BarcodeProfileVersion.version_number)
        ).all()


def get_barcode_profile_version(
    database: Database, product_id: uuid.UUID, version_number: int
) -> BarcodeProfileVersion:
    with database.session() as session:
        _require_product(session, product_id)
        version = session.scalars(
            select(BarcodeProfileVersion).where(
                BarcodeProfileVersion.product_id == product_id,
                BarcodeProfileVersion.version_number == version_number,
            )
        ).one_or_none()
    if version is None:
        raise BarcodeProfileVersionNotFoundError()
    return version


def get_current_barcode_profile(database: Database, product_id: uuid.UUID) -> BarcodeProfileVersion:
    """The version in force: the highest version number of the Product.

    Raises BarcodeProfileNotConfiguredError when the Product has none. Callers
    must treat that as "cannot evaluate", never as a reason to use built-in limits.
    """
    with database.session() as session:
        _require_product(session, product_id)
        version = session.scalars(
            select(BarcodeProfileVersion)
            .where(BarcodeProfileVersion.product_id == product_id)
            .order_by(BarcodeProfileVersion.version_number.desc())
            .limit(1)
        ).one_or_none()
    if version is None:
        raise BarcodeProfileNotConfiguredError()
    return version
