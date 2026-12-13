"""Sync offline: fecha_actualizacion (cursor incremental) + client_uuid (idempotencia push)

Revision ID: 006
Revises: d5c6a7912fa1
Create Date: 2026-09-10
"""
from alembic import op
import sqlalchemy as sa
from app.sqltypes import UTCDateTime


revision = "006"
down_revision = "d5c6a7912fa1"
branch_labels = None
depends_on = None


def upgrade() -> None:
    # Cursor incremental de sincronización (se actualiza en cada UPDATE vía ORM onupdate)
    op.add_column("personas", sa.Column("fecha_actualizacion", UTCDateTime(), server_default=sa.func.now(), nullable=False))
    op.add_column("procesos", sa.Column("fecha_actualizacion", UTCDateTime(), server_default=sa.func.now(), nullable=False))
    op.add_column("huellas", sa.Column("fecha_actualizacion", UTCDateTime(), server_default=sa.func.now(), nullable=False))

    # Backfill: las filas existentes se sincronizan desde su fecha de creación
    # (procesos no tiene fecha_creacion — queda con el server_default)
    op.execute("UPDATE personas SET fecha_actualizacion = fecha_creacion")
    op.execute("UPDATE huellas SET fecha_actualizacion = fecha_creacion")

    # Idempotencia del push batch desde clientes offline
    op.add_column("huellas", sa.Column("client_uuid", sa.String(64), nullable=True))
    op.create_index(
        "uq_huella_client_uuid", "huellas", ["inquilino_id", "client_uuid"],
        unique=True, postgresql_where=sa.text("client_uuid IS NOT NULL"),
    )

    # Índices para las consultas incrementales del endpoint /v2/sync
    op.create_index("ix_personas_fecha_act", "personas", ["inquilino_id", "fecha_actualizacion"])
    op.create_index("ix_procesos_fecha_act", "procesos", ["inquilino_id", "fecha_actualizacion"])
    op.create_index("ix_huellas_fecha_act", "huellas", ["inquilino_id", "fecha_actualizacion"])


def downgrade() -> None:
    op.drop_index("ix_huellas_fecha_act", table_name="huellas")
    op.drop_index("ix_procesos_fecha_act", table_name="procesos")
    op.drop_index("ix_personas_fecha_act", table_name="personas")
    op.drop_index("uq_huella_client_uuid", table_name="huellas")
    op.drop_column("huellas", "client_uuid")
    op.drop_column("huellas", "fecha_actualizacion")
    op.drop_column("procesos", "fecha_actualizacion")
    op.drop_column("personas", "fecha_actualizacion")
