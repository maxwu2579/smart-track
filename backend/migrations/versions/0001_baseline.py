"""Baseline: migration history starts here; no application tables.

Applying it creates only Alembic's own `alembic_version` table. Factory, Batch,
Duplicate, Reject request and History tables are added by later milestones, each
in its own reviewed revision.

Revision ID: 0001
Revises:
Create Date: 2026-10-09
"""

from collections.abc import Sequence

revision: str = "0001"
down_revision: str | Sequence[str] | None = None
branch_labels: str | Sequence[str] | None = None
depends_on: str | Sequence[str] | None = None


def upgrade() -> None:
    pass


def downgrade() -> None:
    pass
