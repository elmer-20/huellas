"""Distribución, evidencias y asistencias del día del examen."""
from datetime import datetime

from sqlalchemy import ForeignKey, Index, String, UniqueConstraint, func
from sqlalchemy.orm import Mapped, mapped_column

from .db import Base
from .services.crypto import EncryptedText
from .sqltypes import JSON_DOCUMENT, UTCDateTime


class AdmissionStatus(Base):
    __tablename__ = "admision_estados"
    inquilino_id: Mapped[int] = mapped_column(ForeignKey("inquilinos.id"), primary_key=True)
    proceso_id: Mapped[int] = mapped_column(ForeignKey("procesos.id"), primary_key=True)
    documento: Mapped[str] = mapped_column(String(32), primary_key=True)
    nombre: Mapped[str] = mapped_column(String(512))
    estado: Mapped[str] = mapped_column(String(64))
    programa: Mapped[str | None] = mapped_column(String(250), nullable=True)


class ExamAssignment(Base):
    __tablename__ = "examen_distribucion"
    __table_args__ = (UniqueConstraint("inquilino_id", "proceso_id", "persona_id", name="uq_examen_distribucion"),)
    id: Mapped[int] = mapped_column(primary_key=True)
    inquilino_id: Mapped[int] = mapped_column(ForeignKey("inquilinos.id"))
    proceso_id: Mapped[int] = mapped_column(ForeignKey("procesos.id"))
    persona_id: Mapped[int] = mapped_column(ForeignKey("personas.id"))
    nombres: Mapped[str] = mapped_column(String(400))
    pabellon: Mapped[str] = mapped_column(String(120))
    aula: Mapped[str] = mapped_column(String(120))
    asiento: Mapped[str | None] = mapped_column(String(20), nullable=True)
    modalidad: Mapped[str | None] = mapped_column(String(120), nullable=True)
    programa: Mapped[str] = mapped_column(String(250))
    foto_b64: Mapped[str | None] = mapped_column(EncryptedText, nullable=True)
    lote: Mapped[str] = mapped_column(String(36))
    cargado_por: Mapped[str] = mapped_column(String(200))
    fecha: Mapped[datetime] = mapped_column(UTCDateTime(), server_default=func.now())


class ExamAttempt(Base):
    __tablename__ = "examen_controles"
    __table_args__ = (Index("ix_examen_controles_proceso", "inquilino_id", "proceso_id"),)
    id: Mapped[str] = mapped_column(String(36), primary_key=True)
    inquilino_id: Mapped[int] = mapped_column(ForeignKey("inquilinos.id"))
    proceso_id: Mapped[int] = mapped_column(ForeignKey("procesos.id"))
    persona_id: Mapped[int | None] = mapped_column(ForeignKey("personas.id"), nullable=True)
    documento_declarado: Mapped[str | None] = mapped_column(String(8), nullable=True)
    mano: Mapped[str] = mapped_column(String(20))
    dedo: Mapped[str] = mapped_column(String(50))
    estado: Mapped[str] = mapped_column(String(60))
    captura_b64: Mapped[str] = mapped_column(EncryptedText)
    evidencia: Mapped[str] = mapped_column(EncryptedText)
    resultado: Mapped[dict] = mapped_column(JSON_DOCUMENT)
    motivo: Mapped[str | None] = mapped_column(String(1000), nullable=True)
    actor: Mapped[str] = mapped_column(String(200))
    fecha: Mapped[datetime] = mapped_column(UTCDateTime(), server_default=func.now())


class ExamAttendance(Base):
    __tablename__ = "examen_asistencias"
    __table_args__ = (UniqueConstraint("inquilino_id", "proceso_id", "persona_id", "canal", name="uq_examen_asistencia"),)
    id: Mapped[int] = mapped_column(primary_key=True)
    inquilino_id: Mapped[int] = mapped_column(ForeignKey("inquilinos.id"))
    proceso_id: Mapped[int] = mapped_column(ForeignKey("procesos.id"))
    persona_id: Mapped[int] = mapped_column(ForeignKey("personas.id"))
    canal: Mapped[str] = mapped_column(String(20))
    condicion: Mapped[str] = mapped_column(String(60))
    control_id: Mapped[str | None] = mapped_column(ForeignKey("examen_controles.id"), nullable=True)
    actor: Mapped[str] = mapped_column(String(200))
    fecha: Mapped[datetime] = mapped_column(UTCDateTime(), server_default=func.now())
