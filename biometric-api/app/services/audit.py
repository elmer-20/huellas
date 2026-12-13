"""Auditoría: registra toda verificación en registro_verificaciones."""

import logging

from sqlalchemy.orm import Session

from ..models import RegistroVerificacion

logger = logging.getLogger(__name__)


def log_verification(
    db: Session,
    *,
    tenant_id: int,
    actor: str,
    endpoint: str,
    accion: str,
    alcance: str = "global",
    persona_id: int | None = None,
    huella_entrada_id: int | None = None,
    candidato_persona_id: int | None = None,
    coincidio: bool = False,
    puntaje: float | None = None,
    ip: str | None = None,
    agente_usuario: str | None = None,
    request_id: str | None = None,
    metadatos: dict | None = None,
) -> None:
    """Escribe un registro de auditoría. No hace commit (lo hace el caller)."""
    entry = RegistroVerificacion(
        inquilino_id=tenant_id,
        actor=actor,
        endpoint=endpoint,
        accion=accion,
        persona_id=persona_id,
        huella_entrada_id=huella_entrada_id,
        candidato_persona_id=candidato_persona_id,
        coincidio=coincidio,
        puntaje=puntaje,
        alcance=alcance,
        ip=ip,
        agente_usuario=agente_usuario,
        request_id=request_id,
        metadatos=metadatos or {},
    )
    db.add(entry)
    db.flush()


def log_event(
    db: Session,
    *,
    tenant_id: int,
    actor: str,
    endpoint: str,
    accion: str,
    alcance: str = "global",
    persona_id: int | None = None,
    ip: str | None = None,
    agente_usuario: str | None = None,
    request_id: str | None = None,
    metadatos: dict | None = None,
) -> None:
    """Auditoría genérica para CRUD (sin puntaje/coincidencia)."""
    log_verification(
        db,
        tenant_id=tenant_id,
        actor=actor,
        endpoint=endpoint,
        accion=accion,
        alcance=alcance,
        persona_id=persona_id,
        ip=ip,
        agente_usuario=agente_usuario,
        request_id=request_id,
        metadatos=metadatos,
    )
