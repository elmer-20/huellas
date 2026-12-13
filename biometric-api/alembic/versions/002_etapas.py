"""Etapas: tabla propia y eliminación de la columna JSONB de procesos

Revision ID: 002
Revises: 001
Create Date: 2026-08-29
"""
from alembic import op
import sqlalchemy as sa
from app.sqltypes import JSON_DOCUMENT, json_default


revision = "002"
down_revision = "001"
branch_labels = None
depends_on = None


def upgrade() -> None:
    # 1. Eliminar la columna JSONB obsoleta de procesos
    op.drop_column("procesos", "etapas")

    # 2. Crear tabla etapas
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


def downgrade() -> None:
    op.drop_index("ix_etapas_proceso", table_name="etapas")
    op.drop_table("etapas")
    op.add_column(
        "procesos",
        sa.Column("etapas", JSON_DOCUMENT, server_default=json_default(op.get_bind().dialect.name)),
    )
