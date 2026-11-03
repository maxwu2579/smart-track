"""User accounts, station-bound sessions and append-only application audit events."""
from alembic import op
import sqlalchemy as sa
from sqlalchemy.dialects.postgresql import JSONB

revision = "0012"
down_revision = "0011"
branch_labels = None
depends_on = None


def upgrade() -> None:
    op.create_table(
        "user_accounts",
        sa.Column("id", sa.Uuid(), primary_key=True),
        sa.Column("factory_id", sa.Uuid(), sa.ForeignKey("factories.id", ondelete="RESTRICT")),
        sa.Column("username", sa.String(64), nullable=False),
        sa.Column("username_key", sa.String(64, collation="C"), nullable=False, unique=True),
        sa.Column("display_name", sa.String(64), nullable=False),
        sa.Column("role", sa.String(16), nullable=False),
        sa.Column("password_hash", sa.Text(), nullable=False),
        sa.Column("can_export_history", sa.Boolean(), nullable=False, server_default=sa.text("false")),
        sa.Column("active", sa.Boolean(), nullable=False, server_default=sa.text("true")),
        sa.Column("failed_attempts", sa.Integer(), nullable=False, server_default="0"),
        sa.Column("locked_until", sa.DateTime(timezone=True)),
        sa.Column("password_changed_at", sa.DateTime(timezone=True), nullable=False, server_default=sa.func.now()),
        sa.Column("created_at", sa.DateTime(timezone=True), nullable=False, server_default=sa.func.now()),
        sa.Column("updated_at", sa.DateTime(timezone=True), nullable=False, server_default=sa.func.now()),
        sa.Column("version_number", sa.Integer(), nullable=False, server_default="1"),
        sa.CheckConstraint("role IN ('SUPER', 'FACTORY_ADMIN', 'OPERATOR')", name="role"),
        sa.CheckConstraint("(role = 'SUPER' AND factory_id IS NULL) OR (role <> 'SUPER' AND factory_id IS NOT NULL)", name="role_factory"),
        sa.CheckConstraint("char_length(username) BETWEEN 1 AND 64 AND username = btrim(username) AND username IS NFC NORMALIZED AND username !~ '[[:cntrl:]]'", name="username"),
        sa.CheckConstraint('username_key = lower(username COLLATE "C")', name="username_key"),
    )
    op.create_index("uq_user_accounts_super", "user_accounts", ["role"], unique=True, postgresql_where=sa.text("role = 'SUPER'"))
    op.create_table(
        "user_sessions",
        sa.Column("id", sa.Uuid(), primary_key=True),
        sa.Column("user_id", sa.Uuid(), sa.ForeignKey("user_accounts.id", ondelete="RESTRICT"), nullable=False),
        sa.Column("station_id", sa.Uuid(), sa.ForeignKey("stations.id", ondelete="RESTRICT")),
        sa.Column("token_sha256", sa.CHAR(64), nullable=False, unique=True),
        sa.Column("created_at", sa.DateTime(timezone=True), nullable=False, server_default=sa.func.now()),
        sa.Column("last_seen_at", sa.DateTime(timezone=True), nullable=False),
        sa.Column("expires_at", sa.DateTime(timezone=True), nullable=False),
        sa.Column("ended_at", sa.DateTime(timezone=True)),
        sa.Column("end_reason", sa.String(16)),
        sa.CheckConstraint("token_sha256 ~ '^[0-9a-f]{64}$'", name="token_sha256_hex"),
    )
    op.create_table(
        "audit_events",
        sa.Column("id", sa.Uuid(), primary_key=True),
        sa.Column("occurred_at", sa.DateTime(timezone=True), nullable=False, server_default=sa.func.now()),
        sa.Column("factory_id", sa.Uuid(), sa.ForeignKey("factories.id", ondelete="RESTRICT")),
        sa.Column("station_id", sa.Uuid(), sa.ForeignKey("stations.id", ondelete="RESTRICT")),
        sa.Column("actor_user_id", sa.Uuid(), sa.ForeignKey("user_accounts.id", ondelete="RESTRICT")),
        sa.Column("actor_username", sa.String(64)),
        sa.Column("action", sa.String(48), nullable=False),
        sa.Column("target_type", sa.String(32)),
        sa.Column("target_id", sa.Uuid()),
        sa.Column("details", JSONB(), nullable=False, server_default=sa.text("'{}'::jsonb")),
    )


def downgrade() -> None:
    op.drop_table("audit_events")
    op.drop_table("user_sessions")
    op.drop_index("uq_user_accounts_super", table_name="user_accounts")
    op.drop_table("user_accounts")
