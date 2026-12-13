"""Operadores locales y paquetes de examen."""
from alembic import op

revision = "011"
down_revision = "010"
branch_labels = None
depends_on = None


def upgrade():
    from app.exam_transfer_models import ExamLocalPhoto, ExamPackage, LocalExamOperator
    for model in (LocalExamOperator, ExamPackage, ExamLocalPhoto):
        model.__table__.create(op.get_bind())


def downgrade():
    op.drop_table("examen_fotos_locales")
    op.drop_table("examen_paquetes")
    op.drop_table("examen_operadores_locales")
