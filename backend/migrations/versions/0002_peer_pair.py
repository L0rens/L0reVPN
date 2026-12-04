"""Keep one reusable address allocation per device and server."""
from alembic import op

revision = "0002"
down_revision = "0001"


def upgrade():
    op.create_unique_constraint("peer_device_server_unique", "server_peers", ["device_id", "server_id"])


def downgrade():
    op.drop_constraint("peer_device_server_unique", "server_peers", type_="unique")
