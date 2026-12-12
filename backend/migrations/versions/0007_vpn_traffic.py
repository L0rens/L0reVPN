"""Store the measured traffic rate of each VPN interface."""
from alembic import op

revision = "0007"
down_revision = "0006"


def upgrade():
    op.execute("""ALTER TABLE vpn_servers ADD COLUMN vpn_traffic_bps bigint
                  CHECK (vpn_traffic_bps >= 0)""")


def downgrade():
    op.drop_column("vpn_servers", "vpn_traffic_bps")
