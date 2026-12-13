"""add motivo_observacion match_con_id

Revision ID: d5c6a7912fa1
Revises: 004
Create Date: 2026-09-02 12:06:39.403882
"""
from alembic import op
import sqlalchemy as sa


revision = 'd5c6a7912fa1'
down_revision = '004'
branch_labels = None
depends_on = None


def upgrade() -> None:
    op.add_column('huellas', sa.Column('motivo_observacion', sa.String(length=200), nullable=True))
    op.add_column('huellas', sa.Column('match_con_id', sa.Integer(), nullable=True))


def downgrade() -> None:
    op.drop_column('huellas', 'match_con_id')
    op.drop_column('huellas', 'motivo_observacion')
