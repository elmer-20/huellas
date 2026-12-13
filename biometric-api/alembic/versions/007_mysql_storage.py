"""Completar almacenamiento de imagen y ampliar campos cifrados para MySQL.

Revision ID: 007
Revises: 006
"""

from alembic import op
import sqlalchemy as sa
from sqlalchemy.dialects.mysql import LONGTEXT

revision = "007"
down_revision = "006"
branch_labels = None
depends_on = None


def upgrade():
    op.add_column("huellas", sa.Column("imagen_path", sa.String(500), nullable=True))
    if op.get_bind().dialect.name in ("mysql", "mariadb"):
        for table, column, nullable in (
            ("huellas", "plantilla_b64", False),
            ("huellas", "imagen_b64", True),
            ("huellas_referencia", "plantilla_b64", False),
        ):
            op.alter_column(table, column, existing_type=sa.Text(),
                            type_=LONGTEXT(), existing_nullable=nullable)


def downgrade():
    # Conservar LONGTEXT evita truncar datos ya guardados.
    op.drop_column("huellas", "imagen_path")
