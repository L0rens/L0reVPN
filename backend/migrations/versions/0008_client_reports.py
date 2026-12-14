"""Problem reports that users send from the apps; the Telegram bot forwards them to the administrators."""
from alembic import op

revision = "0008"
down_revision = "0007"


def upgrade():
    op.execute("""
        CREATE TABLE client_reports (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            platform text NOT NULL CHECK (platform IN ('android','windows','linux')),
            app_version text,
            comment text,
            details text NOT NULL,
            created_at timestamptz NOT NULL DEFAULT now(),
            delivered_at timestamptz
        )
    """)
    op.execute("CREATE INDEX client_reports_pending ON client_reports (created_at) WHERE delivered_at IS NULL")
    op.execute("CREATE INDEX client_reports_user ON client_reports (user_id, created_at)")


def downgrade():
    op.drop_table("client_reports")
