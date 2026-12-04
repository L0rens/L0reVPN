"""Track peer overrides set by an administrator."""
import sqlalchemy as sa
from alembic import op

revision = "0003"
down_revision = "0002"


def upgrade():
    op.add_column("server_peers", sa.Column("blocked_at", sa.DateTime(timezone=True)))


def downgrade():
    op.drop_column("server_peers", "blocked_at")
