"""Etapa como columna en huellas/inscripciones (en lugar de tabla aparte)

Revision ID: 003
Revises: 002
Create Date: 2026-08-29
"""
from alembic import op
import sqlalchemy as sa


revision = "003"
down_revision = "002"
branch_labels = None
depends_on = None


def upgrade() -> None:
    # 1. Borrar la tabla etapas creada en la migración anterior
    op.drop_index("ix_etapas_proceso", table_name="etapas")
    op.drop_table("etapas")

    # 2. Etapa como etiqueta en huellas e inscripciones (solo para mostrar/filtrar)
    op.add_column("huellas", sa.Column("etapa", sa.String(100), nullable=True))
    op.add_column("inscripciones", sa.Column("etapa", sa.String(100), nullable=True))


def downgrade() -> None:
    op.drop_column("inscripciones", "etapa")
    op.drop_column("huellas", "etapa")

    op.create_table(
        "etapas",
        sa.Column("id", sa.Integer, primary_key=True),
        sa.Column("inquilino_id", sa.Integer, sa.ForeignKey("inquilinos.id"), nullable=False),
        sa.Column("proceso_id", sa.Integer, sa.ForeignKey("procesos.id"), nullable=False),
        sa.Column("codigo", sa.String(100), nullable=False),
        sa.Column("nombre", sa.String(200), nullable=False),
        sa.Column("orden", sa.Integer, server_default="0", nullable=False),
        sa.Column("tipo", sa.String(20), server_default="enroll", nullable=False),
        sa.Column("umbral", sa.Float, nullable=True),
        sa.Column("requiere_huellas", sa.Integer, nullable=True),
        sa.Column("activo", sa.Boolean, server_default=sa.text("true"), nullable=False),
        sa.UniqueConstraint("proceso_id", "codigo", name="uq_etapa_proceso_codigo"),
    )
    op.create_index("ix_etapas_proceso", "etapas", ["proceso_id"])
