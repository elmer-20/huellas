"""Consulta de evidencias biométricas para una integración autorizada."""

import base64
import hmac
from typing import Literal

from fastapi import APIRouter, Depends, HTTPException, Request, Response
from fastapi.security import HTTPAuthorizationCredentials, HTTPBearer
from pydantic import BaseModel, Field
from sqlalchemy import or_
from sqlalchemy.orm import Session

from .config import settings
from .db import get_db
from .exam_models import ExamAttempt
from .models import Huella, Inquilino, Persona, Proceso
from .security import _check_rate_limit, hash_api_key
from .services import audit, exam_day
from .services.capture_storage import exam_capture_b64
from .services.stages import capture_type

router = APIRouter(prefix="/v2", tags=["Integración biométrica"])
bearer = HTTPBearer(auto_error=False)


class LookupBody(BaseModel):
    dni: str = Field(pattern=r"^[0-9]{8}$")
    proceso_id: int = Field(gt=0, strict=True, description="Código oficial de convocatoria")
    tipo: Literal["inscripcion", "examen", "control_biometrico"]


def lookup_tenant(
    request: Request,
    credentials: HTTPAuthorizationCredentials | None = Depends(bearer),
    db: Session = Depends(get_db),
) -> Inquilino:
    token = settings.BIOMETRIC_LOOKUP_TOKEN
    if (not token or not credentials
            or not hmac.compare_digest(hash_api_key(credentials.credentials), hash_api_key(token))):
        raise HTTPException(401, "Token Bearer inválido.", headers={"WWW-Authenticate": "Bearer"})
    tenant = db.get(Inquilino, settings.BIOMETRIC_LOOKUP_TENANT_ID) if settings.BIOMETRIC_LOOKUP_TENANT_ID else None
    if tenant is None or not tenant.activo:
        raise HTTPException(403, "La integración biométrica no está habilitada.")
    _check_rate_limit(tenant, request)
    return tenant


@router.post("/biometria/consulta/huellas")
def lookup(body: LookupBody, request: Request, response: Response,
           tenant: Inquilino = Depends(lookup_tenant), db: Session = Depends(get_db)):
    tid = tenant.id
    processes = db.query(Proceso).filter_by(codigo=str(body.proceso_id), inquilino_id=tid).limit(2).all()
    if len(processes) > 1:
        raise HTTPException(409, "El código de convocatoria identifica más de un proceso.")
    process = processes[0] if processes else None
    pid = process.id if process else None
    person = db.query(Persona).filter_by(documento=body.dni, inquilino_id=tid).first()
    enrollment = exam_day.enrolled(db, tid, pid, person.id) if process and person else None
    if enrollment is None:
        raise HTTPException(404, "DNI no encontrado en el proceso solicitado.")

    scope = {"inquilino_id": tid, "proceso_id": pid, "persona_id": person.id}
    kind = body.tipo
    fingerprints = [
        row for row in db.query(Huella).filter_by(**scope).order_by(Huella.fecha_creacion.desc(), Huella.id.desc())
        if capture_type(row.etapa) == kind
    ]
    attempts = db.query(ExamAttempt).filter_by(**scope).filter(
        or_(ExamAttempt.documento_declarado == body.dni, ExamAttempt.documento_declarado.is_(None)))
    hands = {}
    for hand in exam_day.HANDS:
        fingerprint = next((row for row in fingerprints if row.mano == hand), None)
        attempt = None
        if kind == "examen":
            attempt = attempts.filter_by(mano=hand).filter(
                ExamAttempt.estado.in_(("verificado", "verificada_usb")),
                ExamAttempt.dedo.in_(exam_day.FINGERS)).order_by(
                ExamAttempt.fecha.desc(), ExamAttempt.id.desc()).first()
        if attempt and (not fingerprint or attempt.fecha >= fingerprint.fecha_creacion):
            image_url = request.url_for(
                "lookup_fingerprint_image", source="examen", record_id=attempt.id)
            hands[hand] = str(image_url.replace(scheme="https"))
        elif fingerprint:
            image_url = request.url_for(
                "lookup_fingerprint_image", source="huella", record_id=str(fingerprint.id))
            hands[hand] = str(image_url.replace(scheme="https"))
        else:
            hands[hand] = None

    audit.log_event(db, tenant_id=tid, actor="integracion_biometrica", endpoint=request.url.path,
                    accion="consulta_biometrica", persona_id=person.id,
                    request_id=getattr(request.state, "request_id", None),
                    metadatos={"proceso_id": pid, "codigo_convocatoria": body.proceso_id, "tipo": kind})
    db.commit()
    response.headers["Cache-Control"] = "no-store"
    return {"dni": body.dni, "proceso_id": body.proceso_id, "etapa": kind, "huellas": hands}


@router.get("/biometria/imagenes/{source}/{record_id}", name="lookup_fingerprint_image")
def lookup_fingerprint_image(
    source: Literal["huella", "examen"],
    record_id: str,
    tenant: Inquilino = Depends(lookup_tenant),
    db: Session = Depends(get_db),
):
    """Entrega una imagen de huella descifrada, protegida por el token de consulta."""
    if source == "huella":
        try:
            fingerprint_id = int(record_id)
        except ValueError as exc:
            raise HTTPException(404, "Huella no encontrada.") from exc
        fingerprint = db.query(Huella).filter_by(id=fingerprint_id, inquilino_id=tenant.id).first()
        encoded = exam_day.image_b64(fingerprint) if fingerprint else None
    else:
        attempt = db.query(ExamAttempt).filter_by(id=record_id, inquilino_id=tenant.id).first()
        encoded = exam_capture_b64(attempt) if attempt else None

    if not encoded:
        raise HTTPException(404, "No hay imagen de huella disponible.")
    try:
        image = base64.b64decode(encoded, validate=True)
    except (ValueError, TypeError) as exc:
        raise HTTPException(422, "La imagen de huella almacenada no es valida.") from exc
    if image.startswith(b"\xff\xd8"):
        media_type = "image/jpeg"
    elif image.startswith(b"BM"):
        media_type = "image/bmp"
    else:
        media_type = "image/png"
    return Response(content=image, media_type=media_type, headers={"Cache-Control": "no-store"})
