"""Track the VPN protocol of enrolled nodes."""
from alembic import op

revision = '0006'
down_revision = '0005'


def upgrade():
    op.execute("""ALTER TABLE vpn_servers ADD COLUMN protocol text NOT NULL DEFAULT 'wireguard'
                  CHECK (protocol IN ('wireguard', 'amneziawg'))""")


def downgrade():
    op.drop_column('vpn_servers', 'protocol')
