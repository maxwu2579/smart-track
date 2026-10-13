"""Scan decisions, Reject Requests, Scan History and the History setting log (Phase 1.1E).

Creates `scan_decisions`, `reject_requests`, `scan_history` and
`history_setting_changes`. Changes no existing table: `event_receipts` and
`global_barcodes` are exactly as revision 0004 left them.

- `scan_decisions`: one row per scan event, keyed by the event receipt. Result
  and reasons; no Barcode text, Camera Score or Camera Count.
- `reject_requests`: at most one per decision (same key), with the original
  Barcode text and the dispatch state. The Barcode column has no index.
- `scan_history`: one row per scan recorded while History is on. No uniqueness
  on the Barcode: repeated observations are all kept.
- `history_setting_changes`: append-only. No row means History is on, so the
  upgrade inserts none.

Not created here: any search index on `scan_history` (they come with the History
query increment), any expiry, any PLC or device table.

Downgrading drops the four tables WITH THEIR ROWS: decisions, Reject Requests
and History are lost. The uniqueness keys and event receipts of revision 0004
remain.

Revision ID: 0005
Revises: 0004
Create Date: 2026-10-13
"""

from collections.abc import Sequence

import sqlalchemy as sa
from alembic import op

revision: str = "0005"
down_revision: str | Sequence[str] | None = "0004"
branch_labels: str | Sequence[str] | None = None
depends_on: str | Sequence[str] | None = None


def _created_at() -> sa.Column:  # type: ignore[type-arg]
    return sa.Column(
        "created_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False
    )


def upgrade() -> None:
    op.create_table(
        "scan_decisions",
        sa.Column("source_event_id", sa.Uuid(), nullable=False),
        sa.Column("result", sa.String(length=8), nullable=False),
        sa.Column("is_duplicate", sa.Boolean(), nullable=False),
        sa.Column("is_low_score", sa.Boolean(), nullable=False),
        sa.Column("is_count_too_short", sa.Boolean(), nullable=False),
        sa.Column("history_recorded", sa.Boolean(), nullable=False),
        _created_at(),
        sa.PrimaryKeyConstraint("source_event_id", name=op.f("pk_scan_decisions")),
        sa.ForeignKeyConstraint(
            ["source_event_id"],
            ["event_receipts.source_event_id"],
            name=op.f("fk_scan_decisions_source_event_id_event_receipts"),
            ondelete="RESTRICT",
        ),
        sa.CheckConstraint(
            "result IN ('PASS', 'RED', 'NO_READ')", name=op.f("ck_scan_decisions_result_known")
        ),
        sa.CheckConstraint(
            "(result = 'RED') = (is_duplicate OR is_low_score OR is_count_too_short)",
            name=op.f("ck_scan_decisions_red_iff_reason"),
        ),
    )
    op.create_table(
        "reject_requests",
        sa.Column("source_event_id", sa.Uuid(), nullable=False),
        sa.Column("barcode", sa.Text(collation="C"), nullable=False),
        sa.Column("state", sa.String(length=16), nullable=False),
        sa.Column("dispatch_attempt_id", sa.Uuid(), nullable=True),
        sa.Column("dispatch_started_at", sa.DateTime(timezone=True), nullable=True),
        sa.Column("dispatch_result_at", sa.DateTime(timezone=True), nullable=True),
        _created_at(),
        sa.PrimaryKeyConstraint("source_event_id", name=op.f("pk_reject_requests")),
        sa.ForeignKeyConstraint(
            ["source_event_id"],
            ["scan_decisions.source_event_id"],
            name=op.f("fk_reject_requests_source_event_id_scan_decisions"),
            ondelete="RESTRICT",
        ),
        sa.CheckConstraint(
            "state IN ('PENDING', 'DISPATCHING', 'DISPATCHED', 'DISPATCH_FAILED', 'UNCERTAIN')",
            name=op.f("ck_reject_requests_state_known"),
        ),
        sa.CheckConstraint(
            "char_length(barcode) BETWEEN 1 AND 256",
            name=op.f("ck_reject_requests_barcode_length"),
        ),
        sa.CheckConstraint(
            "(state = 'PENDING') = (dispatch_attempt_id IS NULL)"
            " AND (dispatch_attempt_id IS NULL) = (dispatch_started_at IS NULL)",
            name=op.f("ck_reject_requests_attempt_iff_started"),
        ),
        sa.CheckConstraint(
            "(state IN ('PENDING', 'DISPATCHING')) = (dispatch_result_at IS NULL)",
            name=op.f("ck_reject_requests_result_time_iff_outcome"),
        ),
    )
    op.create_table(
        "scan_history",
        sa.Column("source_event_id", sa.Uuid(), nullable=False),
        sa.Column("barcode", sa.Text(collation="C"), nullable=False),
        sa.Column("camera_score", sa.Numeric(), nullable=False),
        sa.Column("camera_count", sa.Integer(), nullable=False),
        sa.Column("captured_at", sa.DateTime(timezone=True), nullable=False),
        _created_at(),
        sa.PrimaryKeyConstraint("source_event_id", name=op.f("pk_scan_history")),
        sa.ForeignKeyConstraint(
            ["source_event_id"],
            ["scan_decisions.source_event_id"],
            name=op.f("fk_scan_history_source_event_id_scan_decisions"),
            ondelete="RESTRICT",
        ),
        sa.CheckConstraint(
            "char_length(barcode) <= 256", name=op.f("ck_scan_history_barcode_length")
        ),
    )
    op.create_table(
        "history_setting_changes",
        sa.Column("id", sa.BigInteger(), sa.Identity(always=True), nullable=False),
        sa.Column("enabled", sa.Boolean(), nullable=False),
        sa.Column(
            "changed_at", sa.DateTime(timezone=True), server_default=sa.func.now(), nullable=False
        ),
        sa.PrimaryKeyConstraint("id", name=op.f("pk_history_setting_changes")),
    )


def downgrade() -> None:
    op.drop_table("history_setting_changes")
    op.drop_table("scan_history")
    op.drop_table("reject_requests")
    op.drop_table("scan_decisions")
