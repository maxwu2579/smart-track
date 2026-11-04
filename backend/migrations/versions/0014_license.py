"""Offline license state and append-only applied keys."""
from alembic import op
import sqlalchemy as sa

revision = "0014"
down_revision = "0013"
branch_labels = None
depends_on = None


def upgrade() -> None:
    op.create_table(
        "license_state",
        sa.Column("id", sa.Integer(), primary_key=True),
        sa.Column("last_seen_at", sa.DateTime(timezone=True), nullable=True),
        sa.Column("updated_at", sa.DateTime(timezone=True), nullable=False),
        sa.CheckConstraint("id = 1", name="ck_license_state_singleton"),
    )
    op.create_table(
        "license_keys",
        sa.Column("key_id", sa.LargeBinary(), primary_key=True),
        sa.Column("machine", sa.LargeBinary(), nullable=False),
        sa.Column("issued_day", sa.Integer(), nullable=False),
        sa.Column("duration_days", sa.Integer(), nullable=False),
        sa.Column("signature", sa.LargeBinary(), nullable=False),
        sa.Column("applied_at", sa.DateTime(timezone=True), nullable=False),
        sa.Column("applied_by_user_id", sa.Uuid(), sa.ForeignKey("user_accounts.id", ondelete="RESTRICT"), nullable=True),
        sa.Column("applied_by_username", sa.String(64), nullable=True),
        sa.CheckConstraint("octet_length(key_id) = 8", name="ck_license_keys_key_id_length"),
        sa.CheckConstraint("octet_length(machine) = 8", name="ck_license_keys_machine_length"),
        sa.CheckConstraint("octet_length(signature) = 64", name="ck_license_keys_signature_length"),
        sa.CheckConstraint("duration_days IN (3, 7, 30, 365)", name="ck_license_keys_duration"),
    )


def downgrade() -> None:
    op.drop_table("license_keys")
    op.drop_table("license_state")
