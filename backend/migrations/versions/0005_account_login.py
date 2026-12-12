"""Use login identifiers for administrator-managed accounts."""
from alembic import op

revision = "0005"
down_revision = "0004"


def upgrade():
    op.alter_column("users", "email", new_column_name="login")
    op.execute("DELETE FROM one_time_tokens WHERE purpose = 'reset'")


def downgrade():
    op.alter_column("users", "login", new_column_name="email")
