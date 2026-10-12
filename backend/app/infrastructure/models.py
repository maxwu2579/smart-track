"""ORM models: Factory, Product and versioned Product Barcode Profile (Phase 1.1B).

The tables are created by Alembic revision 0002, never by the application.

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
