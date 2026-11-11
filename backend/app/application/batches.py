"""Use cases for Batch records and their association with Products (Phase 1.1C).

A Batch belongs to one Factory. A Batch can be associated with several
Products, and a Product with several Batches. The association carries no
profile version: every Product keeps its own versioned Barcode Profile.

Records are only ever added. There is no update, no removal of an association
and no delete, and a Batch has no open/closed state here. All of that depends on
decisions that are still pending (MVP requirements, P-12 and P-13) and is not
invented in this module. In particular nothing here says which Batch a scan
belongs to, or whether an association limits which Products may be scanned.

A Batch has no effect on Barcode uniqueness, which is database-wide.
"""

import uuid
from collections.abc import Sequence
from typing import Any

from sqlalchemy import select
from sqlalchemy.dialects.postgresql import insert

from app.application.accounts import record_audit
from app.application.product_configuration import (
    FactoryNotFoundError,
    ProductNotFoundError,
    flush_new_code,
)
from app.domain.product_configuration import validate_code
from app.infrastructure.database import Database
from app.infrastructure.models import Batch, BatchFieldCatalog, BatchProduct, Factory, Product


class BatchError(Exception):
    """Base class. Messages are fixed text and safe to show."""


class BatchNotFoundError(BatchError):
    def __init__(self) -> None:
        super().__init__("The batch does not exist.")


class ProductFactoryMismatchError(BatchError):
    def __init__(self) -> None:
        super().__init__("The product belongs to a different factory than the batch.")


class BatchProductMismatchError(BatchError):
    def __init__(self) -> None:
        super().__init__("The batch belongs to another product.")


class InvalidCartonBatchError(BatchError):
    def __init__(self) -> None:
        super().__init__("A carton batch number is seven digits.")


# --- Batch -----------------------------------------------------------------


def create_batch(database: Database, *, factory_id: uuid.UUID, code: str) -> Batch:
    """Adds a Batch to a Factory. Its code is unique within that Factory.

    Raises DuplicateCodeError when the Factory already has a Batch with this code.
    """
    batch = Batch(factory_id=factory_id, code=validate_code(code))
    with database.transaction() as session:
        if session.get(Factory, factory_id) is None:
            raise FactoryNotFoundError()
        session.add(batch)
        flush_new_code(session)
    return batch


def list_batches(database: Database, factory_id: uuid.UUID) -> Sequence[Batch]:
    with database.session() as session:
        if session.get(Factory, factory_id) is None:
            raise FactoryNotFoundError()
        return session.scalars(
            select(Batch).where(Batch.factory_id == factory_id).order_by(Batch.code.collate("C"))
        ).all()


def get_batch(database: Database, batch_id: uuid.UUID) -> Batch:
    with database.session() as session:
        batch = session.get(Batch, batch_id)
    if batch is None:
        raise BatchNotFoundError()
    return batch


# --- Batch / Product association -------------------------------------------


def add_product_to_batch(
    database: Database, *, batch_id: uuid.UUID, product_id: uuid.UUID
) -> tuple[BatchProduct, bool]:
    """Associates a Product with a Batch of the same Factory.

    Returns the association and whether this call created it. Repeating the call
    is harmless: an existing association is returned unchanged, so a caller that
    does not know whether an earlier attempt was saved can simply send it again.
    """
    with database.transaction() as session:
        batch = session.get(Batch, batch_id)
        if batch is None:
            raise BatchNotFoundError()
        product = session.get(Product, product_id)
        if product is None:
            raise ProductNotFoundError()
        if product.factory_id != batch.factory_id:
            raise ProductFactoryMismatchError()

        # One statement decides "new or already there", so two simultaneous
        # requests for the same pair cannot both insert and neither fails. The
        # composite foreign keys repeat the same-Factory rule in the database.
        created = session.execute(
            insert(BatchProduct)
            .values(batch_id=batch_id, product_id=product_id, factory_id=batch.factory_id)
            .on_conflict_do_nothing(index_elements=["batch_id", "product_id"])
            .returning(BatchProduct.batch_id)
        ).scalar_one_or_none()
        association = session.get(BatchProduct, (batch_id, product_id))
        assert association is not None
    return association, created is not None


def batch_for_carton(database: Database, *, product_id: uuid.UUID, batch_code: str, actor: Any = None,
                     station: Any = None) -> tuple[Batch, bool]:
    """The Batch a scanned carton names for its Product: created (and audited) when the Factory has none.

    A carton barcode is SAP code (6) + batch number (7) + 7 more digits. Any signed-in user may call this,
    which is the only way an operator creates a Batch. The Batch is associated with the Product; a Batch
    of that code already associated with other Products only is refused (BatchProductMismatchError).
    Returns the Batch and whether this call created it.
    """
    if not (isinstance(batch_code, str) and len(batch_code) == 7 and batch_code.isascii() and batch_code.isdigit()):
        raise InvalidCartonBatchError()
    with database.transaction() as session:
        product = session.get(Product, product_id)
        if product is None:
            raise ProductNotFoundError()
        created_id = session.execute(
            insert(Batch).values(id=uuid.uuid4(), factory_id=product.factory_id, code=batch_code)
            .on_conflict_do_nothing(index_elements=["factory_id", "code"]).returning(Batch.id)
        ).scalar_one_or_none()
        batch = session.scalars(select(Batch).where(Batch.factory_id == product.factory_id, Batch.code == batch_code)
                                .with_for_update()).one()
        linked = set(session.scalars(select(BatchProduct.product_id).where(BatchProduct.batch_id == batch.id)))
        if linked and product.id not in linked:
            raise BatchProductMismatchError()
        if product.id not in linked:
            session.execute(insert(BatchProduct).values(batch_id=batch.id, product_id=product.id,
                                                        factory_id=product.factory_id)
                            .on_conflict_do_nothing(index_elements=["batch_id", "product_id"]))
        if created_id is not None:
            record_audit(session, "batch_created_by_carton", actor=actor, station=station,
                         factory_id=product.factory_id,
                         details={"batch_code": batch_code, "product_code": product.code})
        session.flush()
        session.expunge(batch)
    return batch, created_id is not None


def list_batch_products(database: Database, batch_id: uuid.UUID) -> Sequence[Product]:
    with database.session() as session:
        if session.get(Batch, batch_id) is None:
            raise BatchNotFoundError()
        return session.scalars(
            select(Product)
            .join(BatchProduct, BatchProduct.product_id == Product.id)
            .where(BatchProduct.batch_id == batch_id)
            .order_by(Product.code.collate("C"))
        ).all()


def list_product_batches(database: Database, product_id: uuid.UUID) -> Sequence[Batch]:
    with database.session() as session:
        if session.get(Product, product_id) is None:
            raise ProductNotFoundError()
        return session.scalars(
            select(Batch)
            .join(BatchProduct, BatchProduct.batch_id == Batch.id)
            .where(BatchProduct.product_id == product_id)
            .order_by(Batch.code.collate("C"))
        ).all()


# --- Batch field catalogue (Phase 1.1G-M1) ---------------------------------


def list_batch_fields(database: Database, batch_id: uuid.UUID) -> Sequence[BatchFieldCatalog]:
    """The extra-field names recorded for a Batch, in column order (first discovery first).

    Read only. Rows are added by the scan transaction (app.application.scan_events)
    and never changed; the display spelling is that of the first committed discovery.
    """
    with database.session() as session:
        if session.get(Batch, batch_id) is None:
            raise BatchNotFoundError()
        return session.scalars(
            select(BatchFieldCatalog)
            .where(BatchFieldCatalog.batch_id == batch_id)
            .order_by(BatchFieldCatalog.source, BatchFieldCatalog.ordinal)
        ).all()
