"""Modelos SQLAlchemy 2.0 — 7 tablas del esquema biométrico multi-tenant."""

from datetime import datetime

from sqlalchemy import (
    Boolean,
    DateTime,
    Float,
    ForeignKey,
    Index,
    Integer,
    String,
    Text,
    UniqueConstraint,
    func,
    text,
)
from .sqltypes import JSON_DOCUMENT, UTCDateTime
from sqlalchemy.orm import Mapped, mapped_column, relationship

from .db import Base
from .services.crypto import EncryptedText


class Inquilino(Base):
    __tablename__ = "inquilinos"

    id: Mapped[int] = mapped_column(primary_key=True)
    nombre: Mapped[str] = mapped_column(String(200))
    clave_api_hash: Mapped[str] = mapped_column(String(255), unique=True)
    activo: Mapped[bool] = mapped_column(Boolean, default=True)
    configuracion: Mapped[dict] = mapped_column(JSON_DOCUMENT, default=dict)
    fecha_creacion: Mapped[datetime] = mapped_column(UTCDateTime(), server_default=func.now())

    personas: Mapped[list["Persona"]] = relationship(back_populates="inquilino")
    procesos: Mapped[list["Proceso"]] = relationship(back_populates="inquilino")


class Persona(Base):
    __tablename__ = "personas"
    __table_args__ = (
        UniqueConstraint("inquilino_id", "documento", name="uq_persona_inquilino_documento"),
    )

    id: Mapped[int] = mapped_column(primary_key=True)
    inquilino_id: Mapped[int] = mapped_column(ForeignKey("inquilinos.id"))
    documento: Mapped[str] = mapped_column(String(50))
    nombres: Mapped[str] = mapped_column(String(200))
    apellidos: Mapped[str] = mapped_column(String(200))
    metadatos: Mapped[dict | None] = mapped_column(JSON_DOCUMENT, default=dict)
    fecha_creacion: Mapped[datetime] = mapped_column(UTCDateTime(), server_default=func.now())
    fecha_actualizacion: Mapped[datetime] = mapped_column(UTCDateTime(), server_default=func.now(), onupdate=func.now())

    inquilino: Mapped["Inquilino"] = relationship(back_populates="personas")
    inscripciones: Mapped[list["Inscripcion"]] = relationship(back_populates="persona")
    huellas: Mapped[list["Huella"]] = relationship(back_populates="persona")


class Proceso(Base):
    __tablename__ = "procesos"

    id: Mapped[int] = mapped_column(primary_key=True)
    inquilino_id: Mapped[int] = mapped_column(ForeignKey("inquilinos.id"))
    codigo: Mapped[str] = mapped_column(String(100))
    nombre: Mapped[str] = mapped_column(String(200))
    estado: Mapped[str] = mapped_column(String(20), default="activo")  # activo | archivado
    ttl_cache: Mapped[int] = mapped_column(Integer, default=3600)
    fecha_actualizacion: Mapped[datetime] = mapped_column(UTCDateTime(), server_default=func.now(), onupdate=func.now())

    inquilino: Mapped["Inquilino"] = relationship(back_populates="procesos")
    inscripciones: Mapped[list["Inscripcion"]] = relationship(back_populates="proceso")


class Inscripcion(Base):
    __tablename__ = "inscripciones"
    __table_args__ = (
        UniqueConstraint("inquilino_id", "persona_id", "proceso_id", name="uq_inscripcion"),
    )

    id: Mapped[int] = mapped_column(primary_key=True)
    inquilino_id: Mapped[int] = mapped_column(ForeignKey("inquilinos.id"))
    persona_id: Mapped[int] = mapped_column(ForeignKey("personas.id"))
    proceso_id: Mapped[int] = mapped_column(ForeignKey("procesos.id"))
    estado: Mapped[str] = mapped_column(String(20), default="pendiente")  # pendiente | validado | inconsistente | revision
    etapa: Mapped[str | None] = mapped_column(String(100), nullable=True)  # etiqueta de la etapa (registro, verificacion, ...)
    fecha_creacion: Mapped[datetime] = mapped_column(UTCDateTime(), server_default=func.now())

    persona: Mapped["Persona"] = relationship(back_populates="inscripciones")
    proceso: Mapped["Proceso"] = relationship(back_populates="inscripciones")
    huellas: Mapped[list["Huella"]] = relationship(back_populates="inscripcion")


class Huella(Base):
    __tablename__ = "huellas"
    __table_args__ = (
        Index("ix_huellas_inquilino_persona", "inquilino_id", "persona_id"),
        Index("ix_huellas_inquilino_proceso", "inquilino_id", "proceso_id"),
        # Índice parcial para huellas de referencia
        Index("ix_huellas_es_referencia", "inquilino_id", "es_referencia"),
        # Idempotencia del push batch offline (un client_uuid por tenant)
        Index("uq_huella_client_uuid", "inquilino_id", "client_uuid", unique=True, postgresql_where=text("client_uuid IS NOT NULL")),
    )

    id: Mapped[int] = mapped_column(primary_key=True)
    inquilino_id: Mapped[int] = mapped_column(ForeignKey("inquilinos.id"))
    persona_id: Mapped[int] = mapped_column(ForeignKey("personas.id"))
    inscripcion_id: Mapped[int | None] = mapped_column(ForeignKey("inscripciones.id"), nullable=True)
    proceso_id: Mapped[int | None] = mapped_column(ForeignKey("procesos.id"), nullable=True)
    mano: Mapped[str] = mapped_column(String(20))  # derecha | izquierda
    dedo: Mapped[str] = mapped_column(String(50))
    etapa: Mapped[str | None] = mapped_column(String(100), nullable=True)  # etiqueta de la etapa
    plantilla_b64: Mapped[str] = mapped_column(EncryptedText)
    imagen_b64: Mapped[str | None] = mapped_column(EncryptedText, nullable=True)  # legacy: se mantiene para migración, nuevos registros usan imagen_path
    imagen_path: Mapped[str | None] = mapped_column(String(500), nullable=True)  # ruta relativa en STORAGE_DIR
    firma: Mapped[str] = mapped_column(Text)
    es_referencia: Mapped[bool] = mapped_column(Boolean, default=False)
    estado_consistencia: Mapped[str] = mapped_column(String(20), default="pendiente")  # consistente | observado | rechazado | inconsistente | pendiente
    puntaje_consistencia: Mapped[float | None] = mapped_column(Float, nullable=True)
    motivo_observacion: Mapped[str | None] = mapped_column(String(200), nullable=True)
    match_con_id: Mapped[int | None] = mapped_column(Integer, nullable=True)
    client_uuid: Mapped[str | None] = mapped_column(String(64), nullable=True)  # idempotencia del sync batch
    fecha_creacion: Mapped[datetime] = mapped_column(UTCDateTime(), server_default=func.now())
    fecha_actualizacion: Mapped[datetime] = mapped_column(UTCDateTime(), server_default=func.now(), onupdate=func.now())

    persona: Mapped["Persona"] = relationship(back_populates="huellas")
    inscripcion: Mapped["Inscripcion | None"] = relationship(back_populates="huellas")
    referencias: Mapped[list["HuellaReferencia"]] = relationship(back_populates="huella")


class HuellaReferencia(Base):
    __tablename__ = "huellas_referencia"
    __table_args__ = (
        UniqueConstraint("inquilino_id", "persona_id", "mano", "dedo", name="uq_huella_referencia"),
    )

    id: Mapped[int] = mapped_column(primary_key=True)
    inquilino_id: Mapped[int] = mapped_column(ForeignKey("inquilinos.id"))
    persona_id: Mapped[int] = mapped_column(ForeignKey("personas.id"))
    huella_id: Mapped[int] = mapped_column(ForeignKey("huellas.id"))
    mano: Mapped[str] = mapped_column(String(20))
    dedo: Mapped[str] = mapped_column(String(50))
    plantilla_b64: Mapped[str] = mapped_column(EncryptedText)
    firma: Mapped[str] = mapped_column(Text)

    huella: Mapped["Huella"] = relationship(back_populates="referencias")


class RegistroVerificacion(Base):
    __tablename__ = "registro_verificaciones"
    __table_args__ = (
        Index("ix_verificaciones_inquilino_fecha", "inquilino_id", "fecha"),
    )

    id: Mapped[int] = mapped_column(primary_key=True)
    inquilino_id: Mapped[int] = mapped_column(ForeignKey("inquilinos.id"))
    actor: Mapped[str] = mapped_column(String(200))
    endpoint: Mapped[str] = mapped_column(String(200))
    accion: Mapped[str] = mapped_column(String(100))
    persona_id: Mapped[int | None] = mapped_column(ForeignKey("personas.id"), nullable=True)
    huella_entrada_id: Mapped[int | None] = mapped_column(ForeignKey("huellas.id"), nullable=True)
    candidato_persona_id: Mapped[int | None] = mapped_column(ForeignKey("personas.id"), nullable=True)
    coincidio: Mapped[bool] = mapped_column(Boolean, default=False)
    puntaje: Mapped[float | None] = mapped_column(Float, nullable=True)
    alcance: Mapped[str] = mapped_column(String(100))  # proceso_id o "global"
    ip: Mapped[str | None] = mapped_column(String(100), nullable=True)
    agente_usuario: Mapped[str | None] = mapped_column(String(500), nullable=True)
    request_id: Mapped[str | None] = mapped_column(String(100), nullable=True)
    metadatos: Mapped[dict | None] = mapped_column(JSON_DOCUMENT, default=dict)
    fecha: Mapped[datetime] = mapped_column(UTCDateTime(), server_default=func.now())
