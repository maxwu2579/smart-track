"""Operator fixed fields: configuration and resolution (Phase 1.1G-M2).

Configuration is added and changed here; it is never deleted. Every change
writes a new version and names the version it was made from, so a stale or
repeated edit is refused instead of applied twice. Uniqueness of a name per
target, among enabled fields, is the database's (a partial unique index).

`resolve_in_session` is the one rule for which fields apply to a scan (owner
decision D7: Batch > Product > Factory, names compared by their ASCII key). The
scan transaction calls it once, so a scan sees one consistent state of the
configuration: a single SELECT reads one snapshot of committed rows. A change
committed later applies to later scans only; nothing here rewrites a recorded
scan (D10). The Windows Console refuses edits while it runs production (D9);
that is a rule of that window, not a lock here.
"""

import uuid
from collections.abc import Sequence
from dataclasses import dataclass

from sqlalchemy import and_, or_, select
from sqlalchemy.exc import IntegrityError
from sqlalchemy.orm import Session

from app.application.batches import BatchNotFoundError
from app.application.product_configuration import FactoryNotFoundError, ProductNotFoundError
from app.domain.camera_fields import name_key
from app.domain.custom_fields import (
    SCOPE_PRECEDENCE,
    FieldScope,
    validate_fixed_name,
    validate_fixed_value,
    validate_scope,
)
from app.domain.product_configuration import InvalidConfigurationValueError
from app.infrastructure.database import Database
from app.infrastructure.models import Batch, CustomField, CustomFieldVersion, Factory, Product

_UNIQUE_VIOLATION = "23505"


class CustomFieldError(Exception):
    """Base class. Messages are fixed text and safe to show."""


class CustomFieldNotFoundError(CustomFieldError):
    def __init__(self) -> None:
        super().__init__("The fixed field does not exist.")


class TargetFactoryMismatchError(CustomFieldError):
    def __init__(self) -> None:
        super().__init__("The Product or Batch belongs to a different Factory.")


class DuplicateFieldNameError(CustomFieldError):
    def __init__(self) -> None:
        super().__init__(
            "An enabled fixed field with this name (ignoring case) already exists for this target."
        )


class StaleVersionError(CustomFieldError):
    def __init__(self) -> None:
        super().__init__(
            "The fixed field was changed since that version was read. Nothing was changed;"
            " read it again."
        )


@dataclass(frozen=True)
class ResolvedField:
    """One fixed field as it applies to a scan: the snapshot entry."""

    name: str
    value: str
    scope: FieldScope
    custom_field_id: uuid.UUID
    version: int

    @property
    def key(self) -> str:
        return name_key(self.name)

    def stored(self) -> dict[str, object]:
        return {
            "name": self.name,
            "value": self.value,
            "scope": self.scope.value,
            "custom_field_id": str(self.custom_field_id),
            "version": self.version,
        }


# --- configuration --------------------------------------------------------------


def create_custom_field(
    database: Database,
    *,
    factory_id: uuid.UUID,
    scope: object,
    target_id: uuid.UUID,
    name: object,
    value: object,
) -> CustomField:
    """Adds an enabled fixed field (version 1). Validated before anything is written."""
    field_scope = validate_scope(scope)
    field_name = validate_fixed_name(name)
    field_value = validate_fixed_value(value)
    with database.transaction() as session:
        if session.get(Factory, factory_id) is None:
            raise FactoryNotFoundError()
        product_id, batch_id = _target(session, factory_id, field_scope, target_id)
        field = CustomField(
            id=uuid.uuid4(),
            factory_id=factory_id,
            scope=field_scope.value,
            product_id=product_id,
            batch_id=batch_id,
            target_id=target_id,
            name=field_name,
            name_key=name_key(field_name),
            value=field_value,
            enabled=True,
            version_number=1,
        )
        session.add(field)
        _flush(session)
        session.add(_version_of(field))
        session.flush()
        session.refresh(field)
    return field


def update_custom_field(
    database: Database,
    *,
    field_id: uuid.UUID,
    expected_version: object,
    name: object,
    value: object,
    enabled: object,
) -> tuple[CustomField, bool]:
    """Writes the next version, made from `expected_version`. Returns the field and
    whether a version was written (False when nothing differs from the current one).

    The row is locked for the change, so two edits from one version cannot both apply.
    """
    if isinstance(expected_version, bool) or not isinstance(expected_version, int) or expected_version < 1:
        raise InvalidConfigurationValueError("expected_version", "must be a whole number from 1")
    if not isinstance(enabled, bool):
        raise InvalidConfigurationValueError("enabled", "must be true or false")
    field_name = validate_fixed_name(name)
    field_value = validate_fixed_value(value)
    with database.transaction() as session:
        field = session.scalars(
            select(CustomField).where(CustomField.id == field_id).with_for_update()
        ).one_or_none()
        if field is None:
            raise CustomFieldNotFoundError()
        if field.version_number != expected_version:
            raise StaleVersionError()
        if (field.name, field.value, field.enabled) == (field_name, field_value, enabled):
            return field, False
        field.name = field_name
        field.name_key = name_key(field_name)
        field.value = field_value
        field.enabled = enabled
        field.version_number += 1
        _flush(session)
        session.add(_version_of(field))
        session.flush()
        session.refresh(field)
    return field, True


def list_custom_fields(
    database: Database,
    factory_id: uuid.UUID,
    *,
    scope: object = None,
    target_id: uuid.UUID | None = None,
    include_disabled: bool = True,
) -> Sequence[CustomField]:
    field_scope = None if scope is None else validate_scope(scope)
    with database.session() as session:
        if session.get(Factory, factory_id) is None:
            raise FactoryNotFoundError()
        query = select(CustomField).where(CustomField.factory_id == factory_id)
        if field_scope is not None:
            query = query.where(CustomField.scope == field_scope.value)
        if target_id is not None:
            query = query.where(CustomField.target_id == target_id)
        if not include_disabled:
            query = query.where(CustomField.enabled)
        return session.scalars(
            query.order_by(CustomField.scope, CustomField.target_id, CustomField.name_key, CustomField.id)
        ).all()


def list_versions(database: Database, field_id: uuid.UUID) -> Sequence[CustomFieldVersion]:
    with database.session() as session:
        if session.get(CustomField, field_id) is None:
            raise CustomFieldNotFoundError()
        return session.scalars(
            select(CustomFieldVersion)
            .where(CustomFieldVersion.custom_field_id == field_id)
            .order_by(CustomFieldVersion.version_number)
        ).all()


# --- resolution -------------------------------------------------------------------


def resolve_in_session(
    session: Session, *, factory_id: uuid.UUID, product_id: uuid.UUID, batch_id: uuid.UUID | None
) -> list[ResolvedField]:
    """The fixed fields that apply to a scan of this Product (and Batch), in name-key order.

    One SELECT: one consistent snapshot of committed configuration. For a name
    defined at several scopes the most specific wins (D7). Fields of other
    Products, other Batches and other Factories never apply.
    """
    scopes = [
        CustomField.scope == FieldScope.FACTORY.value,
        and_(CustomField.scope == FieldScope.PRODUCT.value, CustomField.product_id == product_id),
    ]
    if batch_id is not None:
        scopes.append(and_(CustomField.scope == FieldScope.BATCH.value, CustomField.batch_id == batch_id))
    rows = session.execute(
        select(
            CustomField.id,
            CustomField.scope,
            CustomField.name,
            CustomField.name_key,
            CustomField.value,
            CustomField.version_number,
        ).where(CustomField.factory_id == factory_id, CustomField.enabled, or_(*scopes))
    ).all()
    chosen: dict[str, ResolvedField] = {}
    for row in rows:
        scope = FieldScope(row.scope)
        current = chosen.get(row.name_key)
        if current is None or SCOPE_PRECEDENCE[scope] > SCOPE_PRECEDENCE[current.scope]:
            chosen[row.name_key] = ResolvedField(row.name, row.value, scope, row.id, row.version_number)
    return [chosen[key] for key in sorted(chosen)]


def effective_fields(
    database: Database, *, product_id: uuid.UUID, batch_id: uuid.UUID | None
) -> list[ResolvedField]:
    """What a scan of this Product (and Batch) would receive now. Read only."""
    with database.session() as session:
        product = session.get(Product, product_id)
        if product is None:
            raise ProductNotFoundError()
        if batch_id is not None:
            batch = session.get(Batch, batch_id)
            if batch is None:
                raise BatchNotFoundError()
            if batch.factory_id != product.factory_id:
                raise TargetFactoryMismatchError()
        return resolve_in_session(
            session, factory_id=product.factory_id, product_id=product_id, batch_id=batch_id
        )


# --- internals -----------------------------------------------------------------------


def _target(
    session: Session, factory_id: uuid.UUID, scope: FieldScope, target_id: uuid.UUID
) -> tuple[uuid.UUID | None, uuid.UUID | None]:
    if scope is FieldScope.FACTORY:
        if target_id != factory_id:
            raise InvalidConfigurationValueError("target_id", "must be the Factory for scope FACTORY")
        return None, None
    if scope is FieldScope.PRODUCT:
        product = session.get(Product, target_id)
        if product is None:
            raise ProductNotFoundError()
        if product.factory_id != factory_id:
            raise TargetFactoryMismatchError()
        return target_id, None
    batch = session.get(Batch, target_id)
    if batch is None:
        raise BatchNotFoundError()
    if batch.factory_id != factory_id:
        raise TargetFactoryMismatchError()
    return None, target_id


def _version_of(field: CustomField) -> CustomFieldVersion:
    return CustomFieldVersion(
        custom_field_id=field.id,
        version_number=field.version_number,
        name=field.name,
        name_key=field.name_key,
        value=field.value,
        enabled=field.enabled,
    )


def _flush(session: Session) -> None:
    try:
        session.flush()
    except IntegrityError as exc:
        if getattr(exc.orig, "sqlstate", None) == _UNIQUE_VIOLATION:
            raise DuplicateFieldNameError() from exc
        raise
