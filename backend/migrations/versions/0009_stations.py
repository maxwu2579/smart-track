"""Stations and station credentials (same-machine production).

Adds the station table, the credential table (SHA-256 digests only, at most one
active credential per station) and one nullable column, `event_receipts.station_id`.

Existing receipts keep a null station: no owner is invented for an event recorded
before stations existed. Nothing else is changed. Downgrading drops the column
and the two tables only.

Revision ID: 0009
Revises: 0008
Create Date: 2026-10-21
"""

from collections.abc import Sequence

import sqlalchemy as sa
from alembic import op

revision: str = "0009"
down_revision: str | Sequence[str] | None = "0008"
branch_labels: str | Sequence[str] | None = None
depends_on: str | Sequence[str] | None = None


def _created_at() -> sa.Column:  # type: ignore[type-arg]
    return sa.Column(
        "created_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False
    )


def upgrade() -> None:
    op.create_table(
        "stations",
        sa.Column("id", sa.Uuid(), nullable=False),
        sa.Column("factory_id", sa.Uuid(), nullable=False),
        sa.Column("code", sa.String(length=64), nullable=False),
        sa.Column("name", sa.String(length=200), nullable=False),
        _created_at(),
        sa.Column("disabled_at", sa.DateTime(timezone=True), nullable=True),
        sa.PrimaryKeyConstraint("id", name=op.f("pk_stations")),
        sa.ForeignKeyConstraint(
            ["factory_id"], ["factories.id"], name=op.f("fk_stations_factory_id_factories"), ondelete="RESTRICT"
        ),
        sa.UniqueConstraint("factory_id", "code", name="uq_stations_factory_id_code"),
        sa.CheckConstraint("char_length(code) >= 1", name=op.f("ck_stations_code_not_empty")),
    )
    op.create_table(
        "station_credentials",
        sa.Column("id", sa.Uuid(), nullable=False),
        sa.Column("station_id", sa.Uuid(), nullable=False),
        sa.Column("secret_sha256", sa.String(length=64), nullable=False),
        _created_at(),
        sa.Column("revoked_at", sa.DateTime(timezone=True), nullable=True),
        sa.PrimaryKeyConstraint("id", name=op.f("pk_station_credentials")),
        sa.ForeignKeyConstraint(
            ["station_id"],
            ["stations.id"],
            name=op.f("fk_station_credentials_station_id_stations"),
            ondelete="RESTRICT",
        ),
        sa.UniqueConstraint("secret_sha256", name="uq_station_credentials_secret_sha256"),
        sa.CheckConstraint(
            "secret_sha256 ~ '^[0-9a-f]{64}$'", name=op.f("ck_station_credentials_secret_sha256_hex")
        ),
    )
    op.create_index(
        "uq_station_credentials_active_station",
        "station_credentials",
        ["station_id"],
        unique=True,
        postgresql_where=sa.text("revoked_at IS NULL"),
    )
    op.add_column("event_receipts", sa.Column("station_id", sa.Uuid(), nullable=True))
    op.create_foreign_key(
        op.f("fk_event_receipts_station_id_stations"),
        "event_receipts",
        "stations",
        ["station_id"],
        ["id"],
        ondelete="RESTRICT",
    )


def downgrade() -> None:
    op.drop_constraint(op.f("fk_event_receipts_station_id_stations"), "event_receipts", type_="foreignkey")
    op.drop_column("event_receipts", "station_id")
    op.drop_index("uq_station_credentials_active_station", table_name="station_credentials")
    op.drop_table("station_credentials")
    op.drop_table("stations")
