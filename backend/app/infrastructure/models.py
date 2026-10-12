"""ORM models: Factory, Product, versioned Product Barcode Profile (Phase 1.1B),
Batch and its association with Products (Phase 1.1C).

The tables are created by Alembic revisions 0002 and 0003, never by the application.

A barcode profile version is written once and never changed or deleted: later
scan records will store the ID of the version that evaluated them, and that
reference only means something if the row stays as it was. The limits have no
column default, so a profile without a Score threshold or an Expected Count
cannot be stored.
"""

import uuid
from datetime import datetime
from decimal import Decimal
from typing import Any

from sqlalchemy import (
    CheckConstraint,
    DateTime,
    ForeignKey,
    ForeignKeyConstraint,
    Index,
    Integer,
    Numeric,
    String,
    UniqueConstraint,
    Uuid,
    func,
)
from sqlalchemy.dialects.postgresql import JSONB
from sqlalchemy.orm import Mapped, mapped_column

from app.domain.product_configuration import CODE_MAX_LENGTH, NAME_MAX_LENGTH
from app.infrastructure.orm_base import Base


class Factory(Base):
    __tablename__ = "factories"
    __table_args__ = (
        UniqueConstraint("code", name="uq_factories_code"),
        CheckConstraint("code <> '' AND code = btrim(code)", name="code_trimmed_not_empty"),
        CheckConstraint("btrim(name) <> ''", name="name_not_blank"),
    )

    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    code: Mapped[str] = mapped_column(String(CODE_MAX_LENGTH))
    name: Mapped[str] = mapped_column(String(NAME_MAX_LENGTH))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class Product(Base):
    __tablename__ = "products"
    __table_args__ = (
        # A code identifies a Product within its Factory, not across Factories.
        UniqueConstraint("factory_id", "code", name="uq_products_factory_id_code"),
        # Lets batch_products refer to a Product together with its Factory.
        UniqueConstraint("id", "factory_id", name="uq_products_id_factory_id"),
        CheckConstraint("code <> '' AND code = btrim(code)", name="code_trimmed_not_empty"),
        CheckConstraint("btrim(name) <> ''", name="name_not_blank"),
    )

    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    factory_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("factories.id", ondelete="RESTRICT"))
    code: Mapped[str] = mapped_column(String(CODE_MAX_LENGTH))
    name: Mapped[str] = mapped_column(String(NAME_MAX_LENGTH))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class BarcodeProfileVersion(Base):
    __tablename__ = "barcode_profile_versions"
    __table_args__ = (
        UniqueConstraint(
            "product_id", "version_number", name="uq_barcode_profile_versions_product_id_version"
        ),
        CheckConstraint("version_number >= 1", name="version_number_positive"),
        CheckConstraint("expected_camera_count >= 1", name="expected_camera_count_positive"),
        # PostgreSQL numeric can hold NaN and infinities; a threshold cannot.
        CheckConstraint(
            "min_camera_score <> 'NaN'::numeric"
            " AND min_camera_score < 'Infinity'::numeric"
            " AND min_camera_score > '-Infinity'::numeric",
            name="min_camera_score_finite",
        ),
        CheckConstraint("jsonb_typeof(barcode_format) = 'object'", name="barcode_format_is_object"),
    )

    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    product_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("products.id", ondelete="RESTRICT"))
    # 1, 2, 3 ... per Product. The highest number is the version in force.
    version_number: Mapped[int] = mapped_column(Integer)
    # Unconstrained numeric: the value is kept exactly as configured (30 stays
    # 30, 30.50 stays 30.50). Whether Camera Score is an integer is not decided.
    min_camera_score: Mapped[Decimal] = mapped_column(Numeric)
    expected_camera_count: Mapped[int] = mapped_column(Integer)
    barcode_format: Mapped[dict[str, Any]] = mapped_column(JSONB)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class Batch(Base):
    """A production grouping within one Factory.

    It has no status column: how a Batch is opened, closed or reopened is not
    decided yet (P-12). It does not scope Barcode uniqueness in any way.
    """

    __tablename__ = "batches"
    __table_args__ = (
        # A code identifies a Batch within its Factory, not across Factories.
        UniqueConstraint("factory_id", "code", name="uq_batches_factory_id_code"),
        # Lets batch_products refer to a Batch together with its Factory.
        UniqueConstraint("id", "factory_id", name="uq_batches_id_factory_id"),
        CheckConstraint("code <> '' AND code = btrim(code)", name="code_trimmed_not_empty"),
    )

    id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True, default=uuid.uuid4)
    factory_id: Mapped[uuid.UUID] = mapped_column(ForeignKey("factories.id", ondelete="RESTRICT"))
    code: Mapped[str] = mapped_column(String(CODE_MAX_LENGTH))
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())


class BatchProduct(Base):
    """Associates a Batch with a Product: many Products per Batch, many Batches per Product.

    Both must belong to the Factory in `factory_id`; the composite foreign keys
    make a link across Factories impossible. The link names no profile version:
    each Product keeps its own versioned Barcode Profile.
    """

    __tablename__ = "batch_products"
    __table_args__ = (
        ForeignKeyConstraint(
            ["batch_id", "factory_id"],
            ["batches.id", "batches.factory_id"],
            name="fk_batch_products_batch_id_batches",
            ondelete="RESTRICT",
        ),
        ForeignKeyConstraint(
            ["product_id", "factory_id"],
            ["products.id", "products.factory_id"],
            name="fk_batch_products_product_id_products",
            ondelete="RESTRICT",
        ),
        Index("ix_batch_products_product_id", "product_id"),
    )

    batch_id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True)
    product_id: Mapped[uuid.UUID] = mapped_column(Uuid, primary_key=True)
    factory_id: Mapped[uuid.UUID] = mapped_column(Uuid)
    created_at: Mapped[datetime] = mapped_column(DateTime(timezone=True), server_default=func.now())
