"""Canonical process IDs exposed by Admision's /api/get-procesos endpoint."""

from fastapi import HTTPException
from sqlalchemy.orm import Session

from ..models import Proceso


def external_process_id(process: Proceso) -> int:
    return canonical_process_code(process.codigo)


def canonical_process_code(code: str) -> int:
    try:
        value = int(code)
    except (TypeError, ValueError):
        raise HTTPException(422, "El ID del proceso debe coincidir con el ID numérico de get-procesos.")
    if value <= 0 or str(value) != code:
        raise HTTPException(422, "El ID del proceso debe coincidir con el ID numérico de get-procesos.")
    return value


def get_process(db: Session, tenant_id: int, external_id: int) -> Proceso:
    process = db.query(Proceso).filter_by(inquilino_id=tenant_id, codigo=str(external_id)).first()
    if process is None:
        raise HTTPException(404, "Proceso no encontrado.")
    return process


def local_process_id(db: Session, tenant_id: int, external_id: int) -> int:
    return get_process(db, tenant_id, external_id).id
