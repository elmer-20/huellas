"""Guarda el programa de estudios por postulante y proceso."""
import sqlalchemy as sa
from alembic import op

revision = "010"
down_revision = "009"
branch_labels = None
depends_on = None


def upgrade():
    op.add_column("admision_estados", sa.Column("programa", sa.String(250), nullable=True))


def downgrade():
    op.drop_column("admision_estados", "programa")
