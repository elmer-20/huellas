"""Distingue administradores locales y operadores de examen."""
import sqlalchemy as sa
from alembic import op

revision = "012"
down_revision = "011"
branch_labels = None
depends_on = None


def upgrade():
    op.add_column("examen_operadores_locales", sa.Column(
        "rol", sa.String(20), nullable=False, server_default="operador"))


def downgrade():
    op.drop_column("examen_operadores_locales", "rol")
