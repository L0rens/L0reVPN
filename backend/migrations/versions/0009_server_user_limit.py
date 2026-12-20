"""Optional limit of simultaneous users per VPN server, set by the administrators (bot command /limit)."""
from alembic import op

revision = "0009"
down_revision = "0008"


def upgrade():
    op.execute("""
        ALTER TABLE vpn_servers ADD COLUMN max_users integer
            CHECK (max_users IS NULL OR max_users BETWEEN 1 AND 10000)
    """)


def downgrade():
    op.execute("ALTER TABLE vpn_servers DROP COLUMN max_users")
