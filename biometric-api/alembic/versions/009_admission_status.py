"""Estados de inscripcion confirmados por Admision."""
from alembic import op
import sqlalchemy as sa

revision = "009"
down_revision = "008"
branch_labels = None
depends_on = None


def upgrade():
    op.create_table("admision_estados",
                    sa.Column("inquilino_id", sa.Integer, sa.ForeignKey("inquilinos.id"), primary_key=True),
                    sa.Column("proceso_id", sa.Integer, sa.ForeignKey("procesos.id"), primary_key=True),
                    sa.Column("documento", sa.String(32), primary_key=True),
                    sa.Column("nombre", sa.String(512), nullable=False),
                    sa.Column("estado", sa.String(64), nullable=False))


def downgrade():
    op.drop_table("admision_estados")
