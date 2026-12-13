"""Distribución de aulas, controles con evidencia y asistencias independientes.

Revision ID: 008
Revises: 007
"""
from alembic import op

revision = "008"
down_revision = "007"
branch_labels = None
depends_on = None


def upgrade():
    from app.exam_models import ExamAssignment, ExamAttempt, ExamAttendance
    for model in (ExamAssignment, ExamAttempt, ExamAttendance):
        model.__table__.create(op.get_bind())


def downgrade():
    for name in ("examen_asistencias", "examen_controles", "examen_distribucion"):
        op.drop_table(name)
