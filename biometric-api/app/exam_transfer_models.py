"""Operadores locales y paquetes del Día de examen."""
from sqlalchemy import ForeignKey, String
from sqlalchemy.orm import Mapped, mapped_column

from .db import Base
from .services.crypto import EncryptedText


class LocalExamOperator(Base):
    __tablename__ = "examen_operadores_locales"
    inquilino_id: Mapped[int] = mapped_column(ForeignKey("inquilinos.id"), primary_key=True)
    proceso_id: Mapped[int] = mapped_column(ForeignKey("procesos.id"), primary_key=True)
    usuario: Mapped[str] = mapped_column(String(64), primary_key=True)
    nombre: Mapped[str] = mapped_column(String(160))
    clave: Mapped[str] = mapped_column(String(128))
    rol: Mapped[str] = mapped_column(String(20), default="operador", server_default="operador")
    activo: Mapped[bool]


class ExamPackage(Base):
    __tablename__ = "examen_paquetes"
    id: Mapped[str] = mapped_column(String(36), primary_key=True)
    inquilino_id: Mapped[int] = mapped_column(ForeignKey("inquilinos.id"), index=True)
    proceso_id: Mapped[int] = mapped_column(ForeignKey("procesos.id"))
    usuario: Mapped[str] = mapped_column(String(64))


class ExamLocalPhoto(Base):
    __tablename__ = "examen_fotos_locales"
    inquilino_id: Mapped[int] = mapped_column(ForeignKey("inquilinos.id"), primary_key=True)
    proceso_id: Mapped[int] = mapped_column(ForeignKey("procesos.id"), primary_key=True)
    documento: Mapped[str] = mapped_column(String(32), primary_key=True)
    foto_b64: Mapped[str] = mapped_column(EncryptedText)
