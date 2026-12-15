"""A NO_READ is rejected (owner decision 2026-12-15).

A scan whose camera read nothing (empty OCR) now has a Reject Request, like a RED: a bottle without a readable code
must not pass. Its Barcode is the empty text that was read, so the Reject Request's Barcode may now be empty. Nothing
is backfilled: earlier NO_READ scans keep having no Reject Request.

Revision ID: 0021
Revises: 0020
"""
from alembic import op

revision = "0021"
down_revision = "0020"
branch_labels = None
depends_on = None

# app.domain.scan_observation.BARCODE_MAX_LENGTH when this revision was written.
_MAX = 256
_NAME = "ck_reject_requests_barcode_length"


def upgrade() -> None:
    op.drop_constraint(op.f(_NAME), "reject_requests", type_="check")
    op.create_check_constraint(op.f(_NAME), "reject_requests", f"char_length(barcode) <= {_MAX}")


def downgrade() -> None:
    # Only when no Reject Request of a NO_READ exists; otherwise nothing is changed.
    op.execute("""
        DO $$ BEGIN
          IF EXISTS (SELECT 1 FROM reject_requests WHERE char_length(barcode) = 0) THEN
            RAISE EXCEPTION 'Reject Requests of NO_READ scans exist; downgrade refused';
          END IF;
        END $$;
    """)
    op.drop_constraint(op.f(_NAME), "reject_requests", type_="check")
    op.create_check_constraint(op.f(_NAME), "reject_requests", f"char_length(barcode) BETWEEN 1 AND {_MAX}")
