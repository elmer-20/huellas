"""Añade asiento y modalidad a la distribución del examen."""
import sqlalchemy as sa
from alembic import op

revision = "013"
down_revision = "012"
branch_labels = None
depends_on = None


def upgrade():
    columns = {column["name"] for column in sa.inspect(op.get_bind()).get_columns(
        "examen_distribucion")}
    if "asiento" not in columns:
        op.add_column("examen_distribucion", sa.Column("asiento", sa.String(20), nullable=True))
    if "modalidad" not in columns:
        op.add_column("examen_distribucion", sa.Column("modalidad", sa.String(120), nullable=True))


def downgrade():
    columns = {column["name"] for column in sa.inspect(op.get_bind()).get_columns(
        "examen_distribucion")}
    if "modalidad" in columns:
        op.drop_column("examen_distribucion", "modalidad")
    if "asiento" in columns:
        op.drop_column("examen_distribucion", "asiento")
