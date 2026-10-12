"""Batch and its association with Products (Phase 1.1C).

Creates `batches` and `batch_products`, and adds a unique constraint on
`products (id, factory_id)` so that the association can refer to a Product
together with its Factory. That constraint changes nothing about Products: `id`
alone was already unique.

A Batch belongs to one Factory. `batch_products` links a Batch with Products of
the same Factory; the composite foreign keys make a cross-Factory link
impossible. The link carries no profile version.

Not created here: any Batch status or lifecycle column, any Duplicate key, scan,
Reject request or History table. Barcode uniqueness is database-wide and is not
scoped by Batch.

Downgrading drops the two tables with their rows and removes the added constraint.

Revision ID: 0003
Revises: 0002
Create Date: 2026-10-12
"""

from collections.abc import Sequence

import sqlalchemy as sa
from alembic import op

revision: str = "0003"
down_revision: str | Sequence[str] | None = "0002"
branch_labels: str | Sequence[str] | None = None
depends_on: str | Sequence[str] | None = None


def upgrade() -> None:
    op.create_unique_constraint(op.f("uq_products_id_factory_id"), "products", ["id", "factory_id"])
    op.create_table(
        "batches",
        sa.Column("id", sa.Uuid(), nullable=False),
        sa.Column("factory_id", sa.Uuid(), nullable=False),
        sa.Column("code", sa.String(length=64), nullable=False),
        sa.Column(
            "created_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False
        ),
        sa.PrimaryKeyConstraint("id", name=op.f("pk_batches")),
        sa.ForeignKeyConstraint(
            ["factory_id"],
            ["factories.id"],
            name=op.f("fk_batches_factory_id_factories"),
            ondelete="RESTRICT",
        ),
        sa.UniqueConstraint("factory_id", "code", name=op.f("uq_batches_factory_id_code")),
        sa.UniqueConstraint("id", "factory_id", name=op.f("uq_batches_id_factory_id")),
        sa.CheckConstraint(
            "code <> '' AND code = btrim(code)",
            name=op.f("ck_batches_code_trimmed_not_empty"),
        ),
    )
    op.create_table(
        "batch_products",
        sa.Column("batch_id", sa.Uuid(), nullable=False),
        sa.Column("product_id", sa.Uuid(), nullable=False),
        sa.Column("factory_id", sa.Uuid(), nullable=False),
        sa.Column(
            "created_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False
        ),
        sa.PrimaryKeyConstraint("batch_id", "product_id", name=op.f("pk_batch_products")),
        sa.ForeignKeyConstraint(
            ["batch_id", "factory_id"],
            ["batches.id", "batches.factory_id"],
            name=op.f("fk_batch_products_batch_id_batches"),
            ondelete="RESTRICT",
        ),
        sa.ForeignKeyConstraint(
            ["product_id", "factory_id"],
            ["products.id", "products.factory_id"],
            name=op.f("fk_batch_products_product_id_products"),
            ondelete="RESTRICT",
        ),
    )
    # "Which Batches is this Product in": the primary key only serves batch_id first.
    op.create_index(op.f("ix_batch_products_product_id"), "batch_products", ["product_id"])


def downgrade() -> None:
    op.drop_index(op.f("ix_batch_products_product_id"), table_name="batch_products")
    op.drop_table("batch_products")
    op.drop_table("batches")
    op.drop_constraint(op.f("uq_products_id_factory_id"), "products", type_="unique")
