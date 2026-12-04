"""Add observed memory and disk metrics to the server catalog."""
from alembic import op

revision = "0004"
down_revision = "0003"


def upgrade():
    op.execute("""
        ALTER TABLE vpn_servers
            ADD COLUMN memory_percent integer CHECK (memory_percent BETWEEN 0 AND 100),
            ADD COLUMN disk_percent integer CHECK (disk_percent BETWEEN 0 AND 100)
    """)


def downgrade():
    op.execute("ALTER TABLE vpn_servers DROP COLUMN disk_percent, DROP COLUMN memory_percent")
