"""History query indexes (Phase 1.1G-M3-1). Indexes only.

The History query (`app.application.history`) orders recorded scans by the
receipt's recorded time, then event ID, newest first, and filters by Batch,
Product, recorded-time range and exact Barcode. Measured with EXPLAIN (ANALYZE)
on 200 000 synthetic receipts (see the Phase 1.1G contract, section 11.3):

- `ix_event_receipts_created_at` (created_at, source_event_id): every page
  without a Batch or Product filter, and time ranges. Without it each page was a
  sequential scan of all receipts.
- `ix_event_receipts_batch_id_created_at` (batch_id, created_at, source_event_id):
  a Batch whose scans are older than most others, and Batch + Product with few
  or no matches. Without it the page walked back through every newer receipt.
- `ix_event_receipts_product_id_created_at` (product_id, created_at, source_event_id):
  the same for a Product whose scans are old or rare.
- `ix_scan_history_barcode` (barcode): an exact Barcode lookup. Without it each
  lookup was a sequential scan of all History rows. The column is COLLATE "C",
  so the index compares byte for byte, like the filter.

No table, column, constraint or data is changed. Revisions 0006 and 0007 are
not modified. Downgrading drops these four indexes only.

Revision ID: 0008
Revises: 0007
Create Date: 2026-10-15
"""

from collections.abc import Sequence

from alembic import op

revision: str = "0008"
down_revision: str | Sequence[str] | None = "0007"
branch_labels: str | Sequence[str] | None = None
depends_on: str | Sequence[str] | None = None

_INDEXES = (
    ("ix_event_receipts_created_at", "event_receipts", ["created_at", "source_event_id"]),
    ("ix_event_receipts_batch_id_created_at", "event_receipts", ["batch_id", "created_at", "source_event_id"]),
    ("ix_event_receipts_product_id_created_at", "event_receipts", ["product_id", "created_at", "source_event_id"]),
    ("ix_scan_history_barcode", "scan_history", ["barcode"]),
)


def upgrade() -> None:
    for name, table, columns in _INDEXES:
        op.create_index(name, table, columns)


def downgrade() -> None:
    for name, table, _ in reversed(_INDEXES):
        op.drop_index(name, table_name=table)
