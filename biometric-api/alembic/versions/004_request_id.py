"""Trazabilidad: request_id en auditoría

Revision ID: 004
Revises: 003
Create Date: 2026-08-29
"""
from alembic import op
import sqlalchemy as sa

revision = "004"
down_revision = "003"
branch_labels = None
depends_on = None


def upgrade() -> None:
    op.add_column("registro_verificaciones", sa.Column("request_id", sa.String(100), nullable=True))
    op.create_index("ix_verificaciones_request_id", "registro_verificaciones", ["request_id"])


def downgrade() -> None:
    op.drop_index("ix_verificaciones_request_id", table_name="registro_verificaciones")
    op.drop_column("registro_verificaciones", "request_id")
