"""Distingue administradores locales y operadores de examen."""
import sqlalchemy as sa
from alembic import op

revision = "012"
down_revision = "011"
branch_labels = None
depends_on = None


def upgrade():
    columns = {column["name"] for column in sa.inspect(op.get_bind()).get_columns(
        "examen_operadores_locales")}
    if "rol" not in columns:
        op.add_column("examen_operadores_locales", sa.Column(
            "rol", sa.String(20), nullable=False, server_default="operador"))


def downgrade():
    columns = {column["name"] for column in sa.inspect(op.get_bind()).get_columns(
        "examen_operadores_locales")}
    if "rol" in columns:
        op.drop_column("examen_operadores_locales", "rol")
