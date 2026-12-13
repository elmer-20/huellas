"""Schema inicial: 7 tablas biométricas multi-tenant

Revision ID: 001
Revises:
Create Date: 2026-08-29
"""
from alembic import op
import sqlalchemy as sa
from app.sqltypes import UTCDateTime
from app.sqltypes import JSON_DOCUMENT, json_default

revision = "001"
down_revision = None
branch_labels = None
depends_on = None


def upgrade() -> None:
    # 1. inquilinos
    op.create_table(
        "inquilinos",
        sa.Column("id", sa.Integer, primary_key=True),
        sa.Column("nombre", sa.String(200), nullable=False),
        sa.Column("clave_api_hash", sa.String(255), unique=True, nullable=False),
        sa.Column("activo", sa.Boolean, server_default=sa.text("true"), nullable=False),
        sa.Column("configuracion", JSON_DOCUMENT, server_default=json_default(op.get_bind().dialect.name), nullable=False),
        sa.Column("fecha_creacion", UTCDateTime(), server_default=sa.func.now(), nullable=False),
    )

    # 2. personas
    op.create_table(
        "personas",
        sa.Column("id", sa.Integer, primary_key=True),
        sa.Column("inquilino_id", sa.Integer, sa.ForeignKey("inquilinos.id"), nullable=False),
        sa.Column("documento", sa.String(50), nullable=False),
        sa.Column("nombres", sa.String(200), nullable=False),
        sa.Column("apellidos", sa.String(200), nullable=False),
        sa.Column("metadatos", JSON_DOCUMENT, server_default=json_default(op.get_bind().dialect.name)),
        sa.Column("fecha_creacion", UTCDateTime(), server_default=sa.func.now(), nullable=False),
        sa.UniqueConstraint("inquilino_id", "documento", name="uq_persona_inquilino_documento"),
    )

    # 3. procesos
    op.create_table(
        "procesos",
        sa.Column("id", sa.Integer, primary_key=True),
        sa.Column("inquilino_id", sa.Integer, sa.ForeignKey("inquilinos.id"), nullable=False),
        sa.Column("codigo", sa.String(100), nullable=False),
        sa.Column("nombre", sa.String(200), nullable=False),
        sa.Column("estado", sa.String(20), server_default="activo", nullable=False),
        sa.Column("etapas", JSON_DOCUMENT, server_default=json_default(op.get_bind().dialect.name)),
        sa.Column("ttl_cache", sa.Integer, server_default="3600", nullable=False),
    )

    # 4. inscripciones
    op.create_table(
        "inscripciones",
        sa.Column("id", sa.Integer, primary_key=True),
        sa.Column("inquilino_id", sa.Integer, sa.ForeignKey("inquilinos.id"), nullable=False),
        sa.Column("persona_id", sa.Integer, sa.ForeignKey("personas.id"), nullable=False),
        sa.Column("proceso_id", sa.Integer, sa.ForeignKey("procesos.id"), nullable=False),
        sa.Column("estado", sa.String(20), server_default="pendiente", nullable=False),
        sa.Column("fecha_creacion", UTCDateTime(), server_default=sa.func.now(), nullable=False),
        sa.UniqueConstraint("inquilino_id", "persona_id", "proceso_id", name="uq_inscripcion"),
    )

    # 5. huellas (histórico)
    op.create_table(
        "huellas",
        sa.Column("id", sa.Integer, primary_key=True),
        sa.Column("inquilino_id", sa.Integer, sa.ForeignKey("inquilinos.id"), nullable=False),
        sa.Column("persona_id", sa.Integer, sa.ForeignKey("personas.id"), nullable=False),
        sa.Column("inscripcion_id", sa.Integer, sa.ForeignKey("inscripciones.id"), nullable=True),
        sa.Column("proceso_id", sa.Integer, sa.ForeignKey("procesos.id"), nullable=True),
        sa.Column("mano", sa.String(20), nullable=False),
        sa.Column("dedo", sa.String(50), nullable=False),
        sa.Column("plantilla_b64", sa.Text, nullable=False),
        sa.Column("imagen_b64", sa.Text, nullable=True),
        sa.Column("firma", sa.Text, nullable=False),
        sa.Column("es_referencia", sa.Boolean, server_default=sa.text("false"), nullable=False),
        sa.Column("estado_consistencia", sa.String(20), server_default="pendiente", nullable=False),
        sa.Column("puntaje_consistencia", sa.Float, nullable=True),
        sa.Column("fecha_creacion", UTCDateTime(), server_default=sa.func.now(), nullable=False),
    )
    op.create_index("ix_huellas_inquilino_persona", "huellas", ["inquilino_id", "persona_id"])
    op.create_index("ix_huellas_inquilino_proceso", "huellas", ["inquilino_id", "proceso_id"])
    op.create_index("ix_huellas_es_referencia", "huellas", ["inquilino_id", "es_referencia"])

    # 6. huellas_referencia (canónica por persona/mano/dedo)
    op.create_table(
        "huellas_referencia",
        sa.Column("id", sa.Integer, primary_key=True),
        sa.Column("inquilino_id", sa.Integer, sa.ForeignKey("inquilinos.id"), nullable=False),
        sa.Column("persona_id", sa.Integer, sa.ForeignKey("personas.id"), nullable=False),
        sa.Column("huella_id", sa.Integer, sa.ForeignKey("huellas.id"), nullable=False),
        sa.Column("mano", sa.String(20), nullable=False),
        sa.Column("dedo", sa.String(50), nullable=False),
        sa.Column("plantilla_b64", sa.Text, nullable=False),
        sa.Column("firma", sa.Text, nullable=False),
        sa.UniqueConstraint("inquilino_id", "persona_id", "mano", "dedo", name="uq_huella_referencia"),
    )

    # 7. registro_verificaciones (auditoría)
    op.create_table(
        "registro_verificaciones",
        sa.Column("id", sa.Integer, primary_key=True),
        sa.Column("inquilino_id", sa.Integer, sa.ForeignKey("inquilinos.id"), nullable=False),
        sa.Column("actor", sa.String(200), nullable=False),
        sa.Column("endpoint", sa.String(200), nullable=False),
        sa.Column("accion", sa.String(100), nullable=False),
        sa.Column("persona_id", sa.Integer, sa.ForeignKey("personas.id"), nullable=True),
        sa.Column("huella_entrada_id", sa.Integer, sa.ForeignKey("huellas.id"), nullable=True),
        sa.Column("candidato_persona_id", sa.Integer, sa.ForeignKey("personas.id"), nullable=True),
        sa.Column("coincidio", sa.Boolean, server_default=sa.text("false"), nullable=False),
        sa.Column("puntaje", sa.Float, nullable=True),
        sa.Column("alcance", sa.String(100), nullable=False),
        sa.Column("ip", sa.String(100), nullable=True),
        sa.Column("agente_usuario", sa.String(500), nullable=True),
        sa.Column("metadatos", JSON_DOCUMENT, server_default=json_default(op.get_bind().dialect.name)),
        sa.Column("fecha", UTCDateTime(), server_default=sa.func.now(), nullable=False),
    )
    op.create_index("ix_verificaciones_inquilino_fecha", "registro_verificaciones", ["inquilino_id", "fecha"])


def downgrade() -> None:
    op.drop_table("registro_verificaciones")
    op.drop_table("huellas_referencia")
    op.drop_table("huellas")
    op.drop_table("inscripciones")
    op.drop_table("procesos")
    op.drop_table("personas")
    op.drop_table("inquilinos")
