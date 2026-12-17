"""Router v2 — 8 endpoints biométricos con autenticación por tenant."""

import base64
import binascii
import json
import logging
import secrets
from datetime import datetime, timezone
from pathlib import Path

from fastapi import APIRouter, Depends, File, Form, HTTPException, Query, Request, UploadFile
from fastapi.responses import JSONResponse, Response
from sqlalchemy import case, func, or_
from sqlalchemy.orm import Session

from .config import get_tenant_config, settings
from .db import get_db
from .models import Huella, HuellaReferencia, Inscripcion, Inquilino, Persona, Proceso, RegistroVerificacion
from .schemas import (
    CandidatoMatch,
    CompareHuellasResponse,
    CompareImagesResponse,
    ComparacionHuellaOut,
    EnrollRequest,
    EnrollResponse,
    HuellaBatchResult,
    HuellaEnrollResult,
    HuellaMinOut,
    IdentifyWithHistoryRequest,
    IdentifyWithHistoryResponse,
    PersonaCreate,
    PersonaDetalle,
    PersonaListResponse,
    PersonaOut,
    PersonaUpdate,
    ProcesoOut,
    ProcessAdminCreate,
    ProcessAdminOut,
    ProcessAdminUpdate,
    SyncEnrollmentItem,
    SyncEnrollmentsRequest,
    TenantCreate,
    TenantCreated,
    TenantListResponse,
    TenantOut,
    TenantUpdate,
    ValidateBatchRequest,
    ValidateBatchResponse,
    ValidateFingerprintRequest,
    ValidateFingerprintResponse,
    Verify11Request,
    Verify11Response,
    Verify1NRequest,
    Verify1NResponse,
)
from .security import get_admin, get_tenant, hash_api_key, validate_file, _detect_mime
from .services import audit, cache, consistency, crypto, fingerprint, matcher
from .services.capture_storage import save_image as _save_huella_image
from .services.stages import capture_type
from .services.process_ids import canonical_process_code, external_process_id, get_process, local_process_id
from .services.crypto import InvalidCiphertextError
from .services.fingerprint import compute_signature, extract_template
from .config import tenant_defaults

logger = logging.getLogger(__name__)
router = APIRouter(prefix="/v2")


# ─── Helpers ─────────────────────────────────────────────────────────────────

def _prepare_template(huella_input, tenant: Inquilino) -> tuple[str, str | None]:
    """Extrae plantilla desde imagen o usa la provista. Devuelve (template_b64, imagen_b64|None)."""
    if huella_input.plantilla_b64:
        return huella_input.plantilla_b64, None
    cfg = get_tenant_config(tenant)
    image_bytes = base64.b64decode(huella_input.imagen_b64)
    validate_file(tenant, image_bytes)
    template = extract_template(image_bytes, cfg["dpi_defecto"])
    return template, huella_input.imagen_b64


def _client_info(request: Request) -> tuple[str, str]:
    """Extrae IP y User-Agent del request."""
    ip = request.client.host if request.client else "unknown"
    ua = request.headers.get("user-agent", "")
    return ip, ua


def _request_id(request: Request) -> str | None:
    return getattr(request.state, "request_id", None) or request.headers.get("X-Request-ID")


def _audit_ctx(request: Request) -> tuple[str, str, str | None]:
    ip, ua = _client_info(request)
    return ip, ua, _request_id(request)


def _escape_like(s: str) -> str:
    return s.replace("\\", "\\\\").replace("%", "\\%").replace("_", "\\_")


async def _huella_a_template(f: UploadFile, tenant: Inquilino) -> tuple[str, str, bytes]:
    """Lee una imagen de huella en BINARIO (multipart) y devuelve
    (plantilla_b64, imagen_b64, raw_bytes). imagen_b64 se mantiene por compatibilidad."""
    data = await f.read()
    if not data:
        raise HTTPException(400, f"Archivo de huella vacío: {f.filename}")
    validate_file(tenant, data)
    tpl = extract_template(data, get_tenant_config(tenant)["dpi_defecto"])
    return tpl, base64.b64encode(data).decode("utf-8"), data


def _load_huella_image(huella: Huella) -> bytes | None:
    """Carga la imagen desde disco (cifrada, imagen_path) o fallback a imagen_b64."""
    if huella.imagen_path:
        base = Path(settings.STORAGE_DIR)
        if not base.is_absolute():
            base = (Path(__file__).resolve().parent.parent / base).resolve()
        p = base / huella.imagen_path
        if p.exists():
            blob = p.read_bytes()
            # Imágenes legacy (pre-cifrado) empiezan con magic bytes conocidos
            if _detect_mime(blob) != "application/octet-stream":
                return blob
            # Lanza InvalidCiphertextError si fue manipulada
            return crypto.decrypt_bytes(blob)
    if huella.imagen_b64:
        try:
            return base64.b64decode(huella.imagen_b64)
        except Exception:
            return None
    return None


# ─── 1. POST /v2/validate-fingerprint ────────────────────────────────────────

@router.post("/validate-fingerprint", response_model=ValidateFingerprintResponse)
async def validate_fingerprint(
    request: Request,
    persona_id: int = Form(...),
    proceso_id: int | None = Form(None),
    mano: str = Form(...),
    dedo: str = Form("indice"),
    huella: UploadFile = File(...),
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Valida la consistencia de una huella (binario) contra las referencias de la persona."""
    cfg = get_tenant_config(tenant)
    template_b64, _, _ = await _huella_a_template(huella, tenant)

    result = consistency.validate_single(
        db, tenant.id, persona_id, template_b64,
        mano, dedo, cfg["umbral"],
    )

    ip, ua = _client_info(request)
    audit.log_verification(
        db, tenant_id=tenant.id, actor=tenant.nombre,
        endpoint="/v2/validate-fingerprint", accion="validar_consistencia",
        persona_id=persona_id, alcance=str(proceso_id or "global"),
        coincidio=result["consistente"], puntaje=result["puntaje"],
        ip=ip, agente_usuario=ua, request_id=_request_id(request),
    )
    db.commit()

    return ValidateFingerprintResponse(
        consistente=result["consistente"],
        puntaje=result["puntaje"],
        mensaje=result["mensaje"],
        detalles=result["detalles"],
    )


# ─── 2. POST /v2/validate-batch ──────────────────────────────────────────────

@router.post("/validate-batch", response_model=ValidateBatchResponse)
async def validate_batch(
    request: Request,
    persona_id: int = Form(...),
    proceso_id: int | None = Form(None),
    manos: list[str] = Form(...),
    dedos: list[str] = Form(...),
    huellas: list[UploadFile] = File(...),
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Valida un lote de huellas (binario) de una inscripción (consistencia + cross-validation)."""
    cfg = get_tenant_config(tenant)
    if len(huellas) != len(manos) or len(huellas) != len(dedos):
        raise HTTPException(400, "La cantidad de archivos, manos y dedos debe coincidir")

    huellas_data = []
    for f, mano, dedo in zip(huellas, manos, dedos):
        template_b64, _, _ = await _huella_a_template(f, tenant)
        huellas_data.append({"mano": mano, "dedo": dedo, "plantilla_b64": template_b64})

    result = consistency.validate_batch(
        db, tenant.id, persona_id, huellas_data, cfg["umbral"],
    )

    ip, ua = _client_info(request)
    audit.log_verification(
        db, tenant_id=tenant.id, actor=tenant.nombre,
        endpoint="/v2/validate-batch", accion="validar_lote",
        persona_id=persona_id, alcance=str(proceso_id or "global"),
        coincidio=result["consistente"],
        ip=ip, agente_usuario=ua, request_id=_request_id(request),
    )
    db.commit()

    return ValidateBatchResponse(
        consistente=result["consistente"],
        total=result["total"],
        huellas=[HuellaBatchResult(**h) for h in result["huellas"]],
    )


# ─── 3. POST /v2/enroll ──────────────────────────────────────────────────────

@router.post("/enroll", response_model=EnrollResponse)
async def enroll(
    request: Request,
    documento: str = Form(...),
    proceso_id: int | None = Form(None),
    mano: str = Form(...),
    dedo: str = Form(...),
    huella: UploadFile = File(...),
    etapa: str | None = Form(None),
    nombres: str = Form(""),
    apellidos: str = Form(""),
    bloquear: bool | None = Form(None),
    observar: bool | None = Form(None),
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Registra UNA huella de una persona (binario). Se acumulan por DNI.
    Campos: documento, proceso_id (opcional), mano, dedo, huella (archivo), etapa (opcional).
    Sin proceso_id se enrola solo al padrón (sin inscripción).
    bloquear/observar vienen del check de la app y sobre-escriben la config del tenant para este request."""
    template_b64, imagen_b64, raw_bytes = await _huella_a_template(huella, tenant)
    firma = compute_signature(template_b64)

    r = _enroll_core(
        db, tenant, request, audit_endpoint="/v2/enroll",
        documento=documento, nombres=nombres, apellidos=apellidos,
        proceso_id=proceso_id, etapa=etapa, mano=mano, dedo=dedo,
        template_b64=template_b64, firma=firma, raw_bytes=raw_bytes,
        imagen_b64=imagen_b64, bloquear=bloquear, observar=observar,
        client_uuid=None,
    )

    if r["idempotente"]:
        return JSONResponse(status_code=200, content={
            "estado": r["estado_consistencia"],
            "huellas": [{"huella_id": r["huella_id"], "estado_consistencia": r["estado_consistencia"], "motivo_observacion": r["motivo_observacion"]}],
            "inscripcion_id": r["inscripcion_id"],
            "persona_id": r["persona_id"],
        })

    return EnrollResponse(
        persona_id=r["persona_id"],
        inscripcion_id=r["inscripcion_id"],
        estado=r["estado"],
        huellas=[HuellaEnrollResult(
            mano=mano, dedo=dedo,
            huella_id=r["huella_id"],
            estado_consistencia=r["estado_consistencia"],
            puntaje_consistencia=r["puntaje_consistencia"],
        )],
    )


def _enroll_core(
    db: Session,
    tenant: Inquilino,
    request: Request,
    *,
    audit_endpoint: str,
    documento: str,
    nombres: str = "",
    apellidos: str = "",
    proceso_id: int | None = None,
    etapa: str | None = None,
    mano: str,
    dedo: str,
    template_b64: str,
    firma: str,
    raw_bytes: bytes,
    imagen_b64: str | None,
    bloquear: bool | None = None,
    observar: bool | None = None,
    client_uuid: str | None = None,
) -> dict:
    """Lógica de enrolamiento compartida entre /v2/enroll (multipart) y el
    push batch de sincronización (/v2/sync/enrollments). Aplica TODAS las reglas
    del tenant (consistencia, idempotencia, una_huella_por_dedo, observaciones).

    Devuelve un dict con el resultado; lanza HTTPException (404/409/422) según
    las reglas. No responde HTTP: el caller decide cómo presentarlo."""
    public_process_id = proceso_id
    if capture_type(etapa) == "examen":
        etapa = "Examen"
    cfg = get_tenant_config(tenant)
    umbral = cfg["umbral"]

    inscripcion = None
    if proceso_id is not None:
        proceso = get_process(db, tenant.id, proceso_id)
        proceso_id = proceso.id
        if proceso.estado != "activo":
            raise HTTPException(400, f"El proceso {proceso_id} no está activo")

    # Buscar o crear persona (solo por DNI)
    persona = db.query(Persona).filter(
        Persona.inquilino_id == tenant.id,
        Persona.documento == documento,
    ).first()
    if not persona:
        persona = Persona(
            inquilino_id=tenant.id,
            documento=documento,
            nombres=nombres or "",
            apellidos=apellidos or "",
            metadatos={},
        )
        db.add(persona)
        db.flush()

    # Buscar o crear inscripción (solo cuando hay proceso)
    if proceso_id is not None:
        inscripcion = db.query(Inscripcion).filter(
            Inscripcion.inquilino_id == tenant.id,
            Inscripcion.persona_id == persona.id,
            Inscripcion.proceso_id == proceso_id,
        ).first()
        if not inscripcion:
            inscripcion = Inscripcion(
                inquilino_id=tenant.id,
                persona_id=persona.id,
                proceso_id=proceso_id,
                estado="pendiente",
                etapa=etapa,
            )
            db.add(inscripcion)
            db.flush()
        else:
            inscripcion.etapa = etapa

    # 1.2 Unicidad: una huella por proceso+etapa+mano+dedo (antes solo proceso) => 409 si ya existe otra para misma etapa
    # Idempotencia 9.1: misma firma + mismo proceso/etapa/mano/dedo => 200 OK
    if cfg.get("una_huella_por_dedo", False):
        qdup = db.query(Huella).filter(
            Huella.inquilino_id == tenant.id,
            Huella.persona_id == persona.id,
            Huella.mano == mano,
            Huella.dedo == dedo,
            Huella.proceso_id == proceso_id,
        )
        # etapa distingue: Inscripción vs Control biométrico etc. Si etapa es None, no filtra
        if etapa:
            qdup = qdup.filter(Huella.etapa == etapa)
        dup = qdup.first()
        if dup:
            if dup.firma == firma:
                # Re-envío idempotente (misma firma): 200 sin duplicar
                return {
                    "idempotente": True,
                    "persona_id": persona.id,
                    "inscripcion_id": dup.inscripcion_id,
                    "estado": dup.estado_consistencia,
                    "estado_consistencia": dup.estado_consistencia,
                    "huella_id": dup.id,
                    "puntaje_consistencia": dup.puntaje_consistencia,
                    "motivo_observacion": dup.motivo_observacion,
                }
            # Guardar intento rechazado como observado encriptado para auditoría (visible en Logs/Archivos/Observadas)
            try:
                huella_obs = Huella(
                    inquilino_id=tenant.id, persona_id=persona.id, inscripcion_id=inscripcion.id if inscripcion else None,
                    proceso_id=proceso_id, mano=mano, dedo=dedo, etapa=etapa,
                    plantilla_b64=template_b64, firma=firma, es_referencia=False,
                    estado_consistencia="observado", puntaje_consistencia=0,
                    motivo_observacion=f"duplicado proceso/etapa/dedo {mano}-{dedo} etapa {etapa or 's/e'} (rechazado 409)",
                    match_con_id=dup.id, client_uuid=client_uuid,
                )
                db.add(huella_obs); db.flush()
                try: huella_obs.imagen_path = _save_huella_image(raw_bytes, tenant.id, persona.id, huella_obs.id); db.flush()
                except Exception: huella_obs.imagen_path = None
                ip, ua, rid = _audit_ctx(request)
                audit.log_event(db, tenant_id=tenant.id, actor=tenant.nombre, endpoint=audit_endpoint, accion="enroll_rechazado_409", persona_id=persona.id, ip=ip, agente_usuario=ua, request_id=rid, metadatos={"motivo":"duplicado proceso/etapa/dedo","mano":mano,"dedo":dedo,"proceso_id":proceso_id,"etapa":etapa,"huella_id":huella_obs.id,"huella_observada_id":huella_obs.id,"match_con_id":dup.id})
                db.commit()
            except: db.rollback()
            raise HTTPException(409, f"Ya existe una huella registrada para {mano} - {dedo} en este proceso/etapa ({etapa or 'sin etapa'}). Se guardó como observado (id {huella_obs.id if 'huella_obs' in locals() and huella_obs.id else '?'}) para auditoría.")

    # Validar consistencia contra las referencias YA registradas de la persona (misma mano/dedo)
    res = consistency.validate_single(
        db, tenant.id, persona.id, template_b64, mano, dedo, umbral,
    )

    # Flags: el check de la app (Form) sobre-escribe la config del tenant
    bloquear_cfg = cfg.get("bloquear_inconsistentes", False)
    observar_cfg = cfg.get("observar_inconsistentes", True)
    bloquear_eff = bloquear if bloquear is not None else bloquear_cfg
    observar_eff = observar if observar is not None else observar_cfg

    if not res["detalles"]:
        # Primera huella de esa mano/dedo: se toma como referencia base
        estado_consistencia = "consistente"
        es_referencia = True
        estado_inscripcion = "validado" if cfg["auto_validar"] else "pendiente"
    elif res["consistente"]:
        estado_consistencia = "consistente"
        es_referencia = True
        estado_inscripcion = "validado" if cfg["auto_validar"] else "pendiente"
    else:
        # Inconsistente: decidir según flags efectivos + guardar trazabilidad 7.1
        motivo = None
        match_con = None
        # detalles contiene candidatos con score; tomar el de mayor puntaje como match_con
        try:
            detalles = res.get("detalles") or []
            if detalles:
                mejor = max(detalles, key=lambda d: d.get("score", 0))
                match_con = mejor.get("huella_id") or mejor.get("id")
                if mejor.get("persona_id") and mejor.get("persona_id") != persona.id:
                    motivo = f"match otro documento {mejor.get('documento','')} score {mejor.get('score')}"
                elif mejor.get("mano") != mano or mejor.get("dedo") != dedo:
                    motivo = f"match mismo DNI distinto dedo {mejor.get('mano')}/{mejor.get('dedo')} score {mejor.get('score')}"
                else:
                    motivo = f"match mismo DNI mismo dedo score {mejor.get('score')}"
        except Exception:
            pass
        if bloquear_eff:
            # Guardar para auditoría encriptada aunque se rechace (visible en Logs/Archivos/Observadas)
            try:
                huella_obs2 = Huella(
                    inquilino_id=tenant.id, persona_id=persona.id, inscripcion_id=inscripcion.id if inscripcion else None,
                    proceso_id=proceso_id, mano=mano, dedo=dedo, etapa=etapa,
                    plantilla_b64=template_b64, firma=firma, es_referencia=False,
                    estado_consistencia="observado", puntaje_consistencia=res['puntaje'],
                    motivo_observacion=motivo or f"inconsistente bloqueada mano {mano} dedo {dedo} puntaje {res['puntaje']}",
                    match_con_id=match_con, client_uuid=client_uuid,
                )
                db.add(huella_obs2); db.flush()
                try: huella_obs2.imagen_path = _save_huella_image(raw_bytes, tenant.id, persona.id, huella_obs2.id); db.flush()
                except Exception: huella_obs2.imagen_path = None
                ip2, ua2, rid2 = _audit_ctx(request)
                audit.log_event(db, tenant_id=tenant.id, actor=tenant.nombre, endpoint=audit_endpoint, accion="enroll_rechazado_422", persona_id=persona.id, ip=ip2, agente_usuario=ua2, request_id=rid2, metadatos={"motivo":motivo,"puntaje":res['puntaje'],"mano":mano,"dedo":dedo, "bloquear":True, "huella_observada_id":huella_obs2.id, "match_con_id":match_con})
                db.commit()
            except: db.rollback()
            raise HTTPException(422, f"Huella inconsistente mano {mano} dedo {dedo} puntaje {res['puntaje']} — no se guardó como referencia pero se guardó encriptada para auditoría (id {huella_obs2.id if 'huella_obs2' in locals() and huella_obs2.id else '?'}) . Revisa Logs/Archivos/Observadas.")
        if observar_eff:
            estado_consistencia = "observado"
            es_referencia = False
            estado_inscripcion = "observado"
        else:
            estado_consistencia = "inconsistente"
            es_referencia = False
            estado_inscripcion = "inconsistente"

    huella_obj = Huella(
        inquilino_id=tenant.id,
        persona_id=persona.id,
        inscripcion_id=inscripcion.id if inscripcion else None,
        proceso_id=proceso_id,
        mano=mano,
        dedo=dedo,
        etapa=etapa,
        plantilla_b64=template_b64,
        imagen_b64=None,  # ya no se guarda en PG
        firma=firma,
        es_referencia=es_referencia,
        estado_consistencia=estado_consistencia,
        puntaje_consistencia=res["puntaje"],
        motivo_observacion=motivo if 'motivo' in locals() and estado_consistencia=="observado" else None,
        match_con_id=match_con if 'match_con' in locals() and estado_consistencia=="observado" else None,
        client_uuid=client_uuid,
    )
    db.add(huella_obj)
    db.flush()
    # Guardar imagen en disco ahora que tenemos huella_obj.id
    try:
        huella_obj.imagen_path = _save_huella_image(raw_bytes, tenant.id, persona.id, huella_obj.id)
        db.flush()
    except Exception as e:
        logger.warning("No se pudo guardar imagen en disco para huella %s: %s", huella_obj.id, e)
        huella_obj.imagen_b64 = imagen_b64  # fallback a BD
        huella_obj.imagen_path = None

    if es_referencia:
        _upsert_reference(db, tenant.id, persona.id, huella_obj.id, {
            "mano": mano, "dedo": dedo,
            "plantilla_b64": template_b64, "firma": firma,
        })

    if inscripcion:
        inscripcion.estado = estado_inscripcion

    # Invalidar cachés al reemplazar referencia: Redis + memoria SourceAFIS (colisión ns="p")
    if es_referencia and proceso_id is not None:
        cache.clear_process_cache(tenant.id, proceso_id)
        fingerprint.invalidate_cache(persona.id, mano, ns="p")

    # Auditoría
    ip, ua = _client_info(request)
    audit.log_verification(
        db, tenant_id=tenant.id, actor=tenant.nombre,
        endpoint=audit_endpoint, accion="inscripcion_huella",
        persona_id=persona.id,
        alcance=str(public_process_id) if public_process_id is not None else "padron",
        coincidio=res["consistente"],
        ip=ip, agente_usuario=ua, request_id=_request_id(request),
        metadatos={"documento": documento, "mano": mano, "dedo": dedo},
    )
    db.commit()

    return {
        "idempotente": False,
        "persona_id": persona.id,
        "inscripcion_id": inscripcion.id if inscripcion else None,
        "estado": estado_inscripcion,
        "estado_consistencia": estado_consistencia,
        "huella_id": huella_obj.id,
        "puntaje_consistencia": res["puntaje"],
        "motivo_observacion": huella_obj.motivo_observacion,
    }


# ─── Huellas observadas (gestión de inconsistencias) ───────────────────────

@router.get("/huellas")
def list_huellas(
    estado_consistencia: str | None = Query(None, description="consistente|inconsistente|observado|pendiente"),
    mano: str | None = Query(None),
    dedo: str | None = Query(None),
    proceso_id: int | None = Query(None),
    limit: int = Query(50, le=200),
    offset: int = Query(0, ge=0),
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Lista huellas del tenant con filtros. Útil para ver observadas."""
    q = db.query(Huella, Persona).join(Persona, Huella.persona_id == Persona.id).filter(Huella.inquilino_id == tenant.id)
    if estado_consistencia:
        q = q.filter(Huella.estado_consistencia == estado_consistencia)
    if mano:
        q = q.filter(Huella.mano == mano)
    if dedo:
        q = q.filter(Huella.dedo == dedo)
    if proceso_id is not None:
        proceso_id = local_process_id(db, tenant.id, proceso_id)
        q = q.filter(Huella.proceso_id == proceso_id)
    total = q.count()
    rows = q.order_by(Huella.fecha_creacion.desc()).limit(limit).offset(offset).all()
    return {
        "total": total,
        "data": [
            {
                "id": h.id, "persona_id": h.persona_id, "documento": p.documento,
                "nombres": p.nombres, "apellidos": p.apellidos,
                "mano": h.mano, "dedo": h.dedo, "etapa": h.etapa,
                "proceso_id": external_process_id(db.get(Proceso, h.proceso_id)) if h.proceso_id else None,
                "estado_consistencia": h.estado_consistencia, "puntaje_consistencia": h.puntaje_consistencia,
                "motivo_observacion": getattr(h, "motivo_observacion", None), "match_con_id": getattr(h, "match_con_id", None),
                "es_referencia": h.es_referencia, "fecha_creacion": h.fecha_creacion,
                "imagen_path": h.imagen_path,
            }
            for h, p in rows
        ],
    }


@router.post("/huellas/{huella_id}/resolver")
def resolver_huella(
    huella_id: int,
    accion: str = Form(..., description="aprobar|rechazar"),
    request: Request = None,
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Resuelve una huella observada: aprobar la convierte en referencia, rechazar la elimina."""
    h = db.query(Huella).filter(Huella.id == huella_id, Huella.inquilino_id == tenant.id).first()
    if not h:
        raise HTTPException(404, f"Huella {huella_id} no encontrada")
    if accion == "aprobar":
        h.estado_consistencia = "consistente"
        h.es_referencia = True
        h.motivo_observacion = None
        h.match_con_id = None
        if h.inscripcion_id:
            insc = db.query(Inscripcion).filter(Inscripcion.id == h.inscripcion_id).first()
            if insc: insc.estado = "validado"
        _upsert_reference(db, tenant.id, h.persona_id, h.id, {"mano": h.mano, "dedo": h.dedo, "plantilla_b64": h.plantilla_b64, "firma": h.firma})
        if h.proceso_id:
            cache.clear_process_cache(tenant.id, h.proceso_id)
            fingerprint.invalidate_cache(h.persona_id, h.mano, ns="p")
        audit.log_event(db, tenant_id=tenant.id, actor=tenant.nombre, endpoint=f"/v2/huellas/{huella_id}/resolver", accion="aprobar_huella", persona_id=h.persona_id, ip=_client_info(request)[0], agente_usuario=_client_info(request)[1], request_id=_request_id(request), metadatos={"huella_id": huella_id})
        db.commit()
        return {"ok": True, "accion": "aprobada", "huella_id": huella_id}
    elif accion == "rechazar":
        # Borrar imagen en disco
        if h.imagen_path:
            try:
                base = Path(settings.STORAGE_DIR)
                if not base.is_absolute():
                    base = (Path(__file__).resolve().parent.parent / base).resolve()
                (base / h.imagen_path).unlink(missing_ok=True)
            except: pass
        # Si era referencia, borrar referencia
        db.query(HuellaReferencia).filter(HuellaReferencia.huella_id == h.id).delete()
        db.delete(h)
        audit.log_event(db, tenant_id=tenant.id, actor=tenant.nombre, endpoint=f"/v2/huellas/{huella_id}/resolver", accion="rechazar_huella", persona_id=h.persona_id, ip=_client_info(request)[0], agente_usuario=_client_info(request)[1], request_id=_request_id(request), metadatos={"huella_id": huella_id})
        db.commit()
        return {"ok": True, "accion": "rechazada", "huella_id": huella_id}
    else:
        raise HTTPException(400, "Acción debe ser aprobar|rechazar")

@router.delete("/huellas/{huella_id}")
def delete_huella(
    huella_id: int,
    request: Request = None,
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Elimina una huella (solo del tenant). Usado para gestión/modificar."""
    h = db.query(Huella).filter(Huella.id == huella_id, Huella.inquilino_id == tenant.id).first()
    if not h:
        raise HTTPException(404, f"Huella {huella_id} no encontrada")
    if h.imagen_path:
        try:
            base = Path(settings.STORAGE_DIR)
            if not base.is_absolute():
                base = (Path(__file__).resolve().parent.parent / base).resolve()
            (base / h.imagen_path).unlink(missing_ok=True)
        except: pass
    db.query(HuellaReferencia).filter(HuellaReferencia.huella_id == h.id).delete()
    db.delete(h)
    if h.proceso_id:
        cache.clear_process_cache(tenant.id, h.proceso_id)
    fingerprint.invalidate_cache(h.persona_id, h.mano, ns="p")
    audit.log_event(db, tenant_id=tenant.id, actor=tenant.nombre, endpoint=f"/v2/huellas/{huella_id}", accion="eliminar_huella", persona_id=h.persona_id, ip=_client_info(request)[0], agente_usuario=_client_info(request)[1], request_id=_request_id(request), metadatos={"huella_id": huella_id})
    db.commit()
    return {"ok": True, "huella_id": huella_id}


def _upsert_reference(db: Session, tenant_id: int, persona_id: int, huella_id: int, h: dict):
    """Crea o actualiza una huella de referencia."""
    ref = db.query(HuellaReferencia).filter(
        HuellaReferencia.inquilino_id == tenant_id,
        HuellaReferencia.persona_id == persona_id,
        HuellaReferencia.mano == h["mano"],
        HuellaReferencia.dedo == h["dedo"],
    ).first()

    if ref:
        ref.huella_id = huella_id
        ref.plantilla_b64 = h["plantilla_b64"]
        ref.firma = h["firma"]
    else:
        db.add(HuellaReferencia(
            inquilino_id=tenant_id,
            persona_id=persona_id,
            huella_id=huella_id,
            mano=h["mano"],
            dedo=h["dedo"],
            plantilla_b64=h["plantilla_b64"],
            firma=h["firma"],
        ))


# ─── 4. POST /v2/verify-1n ───────────────────────────────────────────────────

@router.post("/verify-1n", response_model=Verify1NResponse)
async def verify_1n(
    request: Request,
    proceso_id: int | None = Form(None),
    alcance: str = Form("proceso"),
    mano: str | None = Form(None),
    dedo: str = Form("indice"),
    etapa: str | None = Form(None),
    threshold: float | None = Form(None),
    incluir_observadas: bool | None = Form(None),
    huella: UploadFile = File(...),
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Verificación 1:N. proceso_id, mano y etapa son filtros opcionales.
    Sin proceso_id busca en TODO el tenant (global). incluir_observadas viene del check de la app."""
    cfg = get_tenant_config(tenant)
    umbral = threshold if threshold is not None else cfg["umbral"]
    incluir_eff = incluir_observadas if incluir_observadas is not None else cfg.get("incluir_observadas_en_busqueda", False)

    public_process_id = proceso_id
    if not proceso_id:
        alcance = "global"
        proceso_id = None

    if proceso_id is not None:
        proceso_id = local_process_id(db, tenant.id, proceso_id)
    template_b64, _, _ = await _huella_a_template(huella, tenant)

    result = matcher.verify_1_n(
        db, tenant.id, template_b64, umbral,
        process_id=proceso_id, alcance=alcance, mano=mano, etapa=etapa,
        incluir_observadas=incluir_eff,
    )

    ip, ua = _client_info(request)
    audit.log_verification(
        db, tenant_id=tenant.id, actor=tenant.nombre,
        endpoint="/v2/verify-1n", accion="identificar_1n",
        candidato_persona_id=result.get("persona_id"),
        alcance=str(public_process_id) if alcance == "proceso" else "global",
        coincidio=result["matched"],
        puntaje=result["score"],
        ip=ip, agente_usuario=ua, request_id=_request_id(request),
    )
    db.commit()

    return Verify1NResponse(
        matched=result["matched"],
        persona_id=result.get("persona_id"),
        score=result["score"],
        candidatos=[CandidatoMatch(**c) for c in result.get("candidatos", [])],
    )


# ─── 5. POST /v2/identify-with-history ────────────────────────────────────────

@router.post("/identify-with-history", response_model=IdentifyWithHistoryResponse)
async def identify_with_history(
    request: Request,
    threshold: float | None = Form(None),
    mano: str | None = Form(None),
    etapa: str | None = Form(None),
    incluir_observadas: bool | None = Form(None),
    huella: UploadFile = File(...),
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Búsqueda en el histórico global de huellas (binario). mano/etapa son filtros opcionales."""
    cfg = get_tenant_config(tenant)
    umbral = threshold if threshold is not None else cfg["umbral"]
    incluir_eff = incluir_observadas if incluir_observadas is not None else cfg.get("incluir_observadas_en_busqueda", False)

    template_b64, _, _ = await _huella_a_template(huella, tenant)

    coincidencias = matcher.search_history(
        db, tenant.id, template_b64, umbral, mano=mano, etapa=etapa,
        incluir_observadas=incluir_eff,
    )

    ip, ua = _client_info(request)
    audit.log_verification(
        db, tenant_id=tenant.id, actor=tenant.nombre,
        endpoint="/v2/identify-with-history", accion="buscar_historico",
        alcance="global",
        coincidio=len(coincidencias) > 0,
        ip=ip, agente_usuario=ua, request_id=_request_id(request),
        metadatos={"total_coincidencias": len(coincidencias)},
    )
    db.commit()

    return IdentifyWithHistoryResponse(
        matched=len(coincidencias) > 0,
        total=len(coincidencias),
        coincidencias=[CandidatoMatch(**c) for c in coincidencias],
    )


# ─── 6. POST /v2/verify-11 ───────────────────────────────────────────────────

@router.post("/verify-11", response_model=Verify11Response)
async def verify_11(
    request: Request,
    persona_id: int = Form(...),
    mano: str = Form(...),
    dedo: str = Form("indice"),
    huella: UploadFile = File(...),
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Verificación 1:1 contra una persona concreta (binario)."""
    cfg = get_tenant_config(tenant)

    persona = db.query(Persona).filter(
        Persona.id == persona_id,
        Persona.inquilino_id == tenant.id,
    ).first()
    if not persona:
        raise HTTPException(404, f"Persona {persona_id} no encontrada")

    template_b64, _, _ = await _huella_a_template(huella, tenant)

    result = matcher.verify_1_1(
        db, tenant.id, persona_id, template_b64,
        mano, cfg["umbral"],
    )

    ip, ua = _client_info(request)
    audit.log_verification(
        db, tenant_id=tenant.id, actor=tenant.nombre,
        endpoint="/v2/verify-11", accion="verificar_1_1",
        persona_id=persona_id,
        alcance="persona",
        coincidio=result["matched"],
        puntaje=result["score"],
        ip=ip, agente_usuario=ua, request_id=_request_id(request),
    )
    db.commit()

    return Verify11Response(matched=result["matched"], score=result["score"])


# ─── 6b. POST /v2/compare-images ────────────────────────────────────────────

@router.post("/compare-images", response_model=CompareImagesResponse)
async def compare_images(
    request: Request,
    image1: UploadFile = File(...),
    image2: UploadFile = File(...),
    threshold: float | None = Form(None),
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Comparación 1:1 directa entre dos imágenes de huella."""
    cfg = get_tenant_config(tenant)
    umbral = threshold if threshold is not None else cfg["umbral"]

    tpl1, _, _ = await _huella_a_template(image1, tenant)
    tpl2, _, _ = await _huella_a_template(image2, tenant)

    result = fingerprint.verify_templates_with_threshold(tpl1, tpl2, umbral)

    ip, ua = _client_info(request)
    audit.log_verification(
        db, tenant_id=tenant.id, actor=tenant.nombre,
        endpoint="/v2/compare-images", accion="comparar_imagenes",
        alcance="persona",
        coincidio=result["matched"], puntaje=result["score"],
        ip=ip, agente_usuario=ua, request_id=_request_id(request),
    )
    db.commit()

    return CompareImagesResponse(matched=result["matched"], score=result["score"])


# ─── 6c. GET /v2/huellas/{huella_id}/imagen ─────────────────────────────────

@router.get("/huellas/{huella_id}/imagen")
def get_huella_imagen(
    huella_id: int,
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Devuelve la imagen original (PNG) almacenada de una huella."""
    h = db.query(Huella).filter(
        Huella.id == huella_id, Huella.inquilino_id == tenant.id,
    ).first()
    if not h:
        raise HTTPException(404, f"No hay imagen de huella para {huella_id}")
    try:
        img = _load_huella_image(h)
    except InvalidCiphertextError:
        logger.error("Imagen de huella corrupta o manipulada", extra={"huella_id": huella_id})
        raise HTTPException(422, "Imagen de huella corrupta o manipulada: falló la verificación de integridad")
    if not img:
        raise HTTPException(404, f"No hay imagen de huella para {huella_id}")
    # Detectar mime por magic
    ctype = "image/png"
    if img[:2] == b"\xff\xd8":
        ctype = "image/jpeg"
    elif img[:2] == b"BM":
        ctype = "image/bmp"
    return Response(content=img, media_type=ctype)


# ─── 6d. POST /v2/persons/{persona_id}/compare-huellas ──────────────────────

@router.post("/persons/{persona_id}/compare-huellas", response_model=CompareHuellasResponse)
async def compare_person_huellas(
    request: Request,
    persona_id: int,
    huella: UploadFile = File(...),
    threshold: float | None = Form(None),
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Compara una captura contra TODAS las huellas (histórico) de una persona.
    Equivalente v2 de la comparación 1:N por DNI: devuelve el detalle por huella."""
    cfg = get_tenant_config(tenant)
    umbral = threshold if threshold is not None else cfg["umbral"]

    persona = db.query(Persona).filter(
        Persona.id == persona_id, Persona.inquilino_id == tenant.id,
    ).first()
    if not persona:
        raise HTTPException(404, f"Persona {persona_id} no encontrada")

    probe_b64, _, _ = await _huella_a_template(huella, tenant)

    huellas = (
        db.query(Huella)
        .filter(Huella.persona_id == persona.id, Huella.inquilino_id == tenant.id)
        .order_by(Huella.id)
        .all()
    )

    comparaciones = []
    best_score = 0.0
    for h in huellas:
        r = fingerprint.verify_templates_with_threshold(probe_b64, h.plantilla_b64, umbral)
        score = r["score"]
        if score > best_score:
            best_score = score
        comparaciones.append(ComparacionHuellaOut(
            huella_id=h.id, mano=h.mano, dedo=h.dedo, etapa=h.etapa,
            proceso_id=external_process_id(db.get(Proceso, h.proceso_id)) if h.proceso_id else None,
            es_referencia=h.es_referencia,
            fecha_creacion=h.fecha_creacion,
            score=score, coincide=r["matched"],
        ))

    matched = best_score >= umbral
    ip, ua = _client_info(request)
    audit.log_verification(
        db, tenant_id=tenant.id, actor=tenant.nombre,
        endpoint="/v2/persons/{persona_id}/compare-huellas", accion="comparar_huellas_persona",
        persona_id=persona_id, alcance="persona",
        coincidio=matched, puntaje=round(best_score, 2),
        ip=ip, agente_usuario=ua, request_id=_request_id(request),
        metadatos={"documento": persona.documento, "total": len(comparaciones)},
    )
    db.commit()

    return CompareHuellasResponse(
        matched=matched,
        score=round(best_score, 2),
        total=len(comparaciones),
        comparaciones=comparaciones,
    )


# ─── 7. GET /v2/processes ────────────────────────────────────────────────────

@router.get("/processes", response_model=list[ProcesoOut])
def list_processes(
    estado: str | None = Query(None),
    limit: int = Query(100, le=1000),
    offset: int = Query(0, ge=0),
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Lista los procesos del inquilino."""
    query = db.query(Proceso).filter(Proceso.inquilino_id == tenant.id)
    if estado:
        query = query.filter(Proceso.estado == estado)
    query = query.order_by(Proceso.id.desc()).limit(limit).offset(offset)
    result = []
    for proceso in query.all():
        try:
            public_id = external_process_id(proceso)
        except HTTPException:
            # Los registros antiguos sin código canónico no pueden usarse desde
            # el escritorio; omitirlos evita que bloqueen toda la lista local.
            logger.warning("Omitiendo proceso local no canónico: tenant=%s local_id=%s codigo=%r",
                           tenant.id, proceso.id, proceso.codigo)
            continue
        result.append(ProcesoOut(id=public_id, codigo=proceso.codigo,
                                 nombre=proceso.nombre, estado=proceso.estado))
    return result


@router.post("/processes", response_model=ProcesoOut, status_code=201)
def create_proceso_tenant(
    request: Request,
    body: ProcessAdminCreate,
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Crea un proceso para el tenant autenticado. Si el código ya existe, lo devuelve."""
    canonical_process_code(body.codigo)
    # Ignorar inquilino_id del body y usar el del tenant autenticado
    existente = db.query(Proceso).filter(
        Proceso.inquilino_id == tenant.id,
        Proceso.codigo == body.codigo,
    ).first()
    if existente:
        return ProcesoOut(
            id=external_process_id(existente), inquilino_id=existente.inquilino_id,
            codigo=existente.codigo, nombre=existente.nombre, estado=existente.estado,
        )
    proceso = Proceso(
        inquilino_id=tenant.id,
        codigo=body.codigo,
        nombre=body.nombre,
        estado=body.estado,
        ttl_cache=body.ttl_cache,
    )
    db.add(proceso)
    db.commit()
    db.refresh(proceso)
    ip, ua, rid = _audit_ctx(request)
    audit.log_event(db, tenant_id=tenant.id, actor=tenant.nombre, endpoint="/v2/processes", accion="crear_proceso", ip=ip, agente_usuario=ua, request_id=rid, metadatos={"codigo": proceso.codigo, "nombre": proceso.nombre})
    db.commit()
    return ProcesoOut(
        id=external_process_id(proceso), inquilino_id=proceso.inquilino_id,
        codigo=proceso.codigo, nombre=proceso.nombre, estado=proceso.estado,
    )


@router.put("/processes/{process_id}", response_model=ProcesoOut)
def update_proceso_tenant(
    process_id: int,
    body: ProcessAdminUpdate,
    request: Request,
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Actualiza un proceso del tenant (nombre/estado/ttl)."""
    p = db.query(Proceso).filter(Proceso.codigo == str(process_id), Proceso.inquilino_id == tenant.id).first()
    if not p:
        raise HTTPException(404, f"Proceso {process_id} no encontrado")
    if body.nombre is not None:
        p.nombre = body.nombre
    if body.estado is not None:
        p.estado = body.estado
    if body.ttl_cache is not None:
        p.ttl_cache = body.ttl_cache
    db.commit()
    db.refresh(p)
    ip, ua, rid = _audit_ctx(request)
    audit.log_event(db, tenant_id=tenant.id, actor=tenant.nombre, endpoint=f"/v2/processes/{process_id}", accion="actualizar_proceso", ip=ip, agente_usuario=ua, request_id=rid, metadatos={"codigo": p.codigo})
    db.commit()
    return ProcesoOut(id=external_process_id(p), inquilino_id=p.inquilino_id, codigo=p.codigo, nombre=p.nombre, estado=p.estado)


# ─── 8. GET /v2/persons ──────────────────────────────────────────────────────

@router.get("/persons", response_model=PersonaListResponse)
def list_persons(
    documento: str | None = Query(None),
    nombre: str | None = Query(None),
    limit: int = Query(50, le=1000),
    offset: int = Query(0, ge=0),
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Lista personas con filtros opcionales."""
    query = db.query(Persona).filter(Persona.inquilino_id == tenant.id)
    if documento:
        query = query.filter(Persona.documento.ilike(f"%{_escape_like(documento)}%", escape="\\"))
    if nombre:
        esc = _escape_like(nombre)
        query = query.filter(
            (Persona.nombres.ilike(f"%{esc}%", escape="\\")) | (Persona.apellidos.ilike(f"%{esc}%", escape="\\"))
        )

    total = query.count()
    rows = query.order_by(Persona.id.desc()).limit(limit).offset(offset).all()

    return PersonaListResponse(
        total=total,
        data=[PersonaOut(
            id=p.id, documento=p.documento,
            nombres=p.nombres, apellidos=p.apellidos,
            metadatos=p.metadatos, fecha_creacion=p.fecha_creacion,
        ) for p in rows],
    )


# ─── Tenant config (solo su inquilino) ─────────────────────────────────────

@router.get("/tenant/config")
def get_tenant_config_endpoint(tenant: Inquilino = Depends(get_tenant)):
    """Devuelve la configuración del tenant autenticado."""
    from .config import get_tenant_config as gtc
    return gtc(tenant)

@router.put("/tenant/config")
def update_tenant_config(
    request: Request,
    body: dict,
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Actualiza la configuración del tenant (solo claves permitidas)."""
    from .config import tenant_defaults
    permitidas = set(tenant_defaults().keys())
    cfg = dict(tenant.configuracion or {})
    for k, v in body.items():
        if k in permitidas:
            cfg[k] = v
    tenant.configuracion = cfg
    db.commit()
    db.refresh(tenant)
    ip, ua, rid = _audit_ctx(request)
    audit.log_event(db, tenant_id=tenant.id, actor=tenant.nombre, endpoint="/v2/tenant/config", accion="actualizar_config", ip=ip, agente_usuario=ua, request_id=rid, metadatos=body)
    db.commit()
    from .config import get_tenant_config as gtc
    return gtc(tenant)

@router.post("/persons/{persona_id}/observar")
def observar_persona(
    persona_id: int,
    motivo: str = Form(""),
    request: Request = None,
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Marca todas las huellas de una persona como observadas (solo admin del tenant)."""
    p = db.query(Persona).filter(Persona.id == persona_id, Persona.inquilino_id == tenant.id).first()
    if not p:
        raise HTTPException(404, f"Persona {persona_id} no encontrada")
    huellas = db.query(Huella).filter(Huella.persona_id == p.id, Huella.inquilino_id == tenant.id).all()
    for h in huellas:
        h.estado_consistencia = "observado"
        h.es_referencia = False
    # Borrar referencias para que no participen en búsquedas normales
    db.query(HuellaReferencia).filter(HuellaReferencia.persona_id == p.id, HuellaReferencia.inquilino_id == tenant.id).delete()
    # Invalidar cachés
    for h in huellas:
        if h.proceso_id:
            cache.clear_process_cache(tenant.id, h.proceso_id)
        fingerprint.invalidate_cache(p.id, h.mano, ns="p")
        fingerprint.invalidate_cache(h.id, h.mano, ns="h")
    fingerprint.clear_cache()
    ip, ua, rid = _audit_ctx(request)
    audit.log_event(db, tenant_id=tenant.id, actor=tenant.nombre, endpoint=f"/v2/persons/{persona_id}/observar", accion="observar_persona", persona_id=p.id, ip=ip, agente_usuario=ua, request_id=rid, metadatos={"motivo": motivo, "huellas": len(huellas)})
    db.commit()
    return {"ok": True, "persona_id": persona_id, "huellas_observadas": len(huellas)}


# ─── 8b. CRUD de personas (tenant) ───────────────────────────────────────────

@router.post("/persons", response_model=PersonaOut, status_code=201)
def create_persona(
    request: Request,
    body: PersonaCreate,
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Crea una persona para el tenant (si no existe por documento)."""
    existente = db.query(Persona).filter(
        Persona.inquilino_id == tenant.id,
        Persona.documento == body.documento,
    ).first()
    if existente:
        raise HTTPException(409, f"Ya existe una persona con documento {body.documento}")
    p = Persona(
        inquilino_id=tenant.id,
        documento=body.documento,
        nombres=body.nombres,
        apellidos=body.apellidos,
        metadatos=body.metadatos or {},
    )
    db.add(p)
    db.commit()
    db.refresh(p)
    ip, ua, rid = _audit_ctx(request)
    audit.log_event(db, tenant_id=tenant.id, actor=tenant.nombre, endpoint="/v2/persons", accion="crear_persona", persona_id=p.id, ip=ip, agente_usuario=ua, request_id=rid, metadatos={"documento": p.documento})
    db.commit()
    return PersonaOut(
        id=p.id, documento=p.documento, nombres=p.nombres,
        apellidos=p.apellidos, metadatos=p.metadatos, fecha_creacion=p.fecha_creacion,
    )


@router.get("/persons/{persona_id}", response_model=PersonaDetalle)
def get_persona(
    persona_id: int,
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Obtiene una persona con sus huellas."""
    p = db.query(Persona).filter(
        Persona.id == persona_id, Persona.inquilino_id == tenant.id,
    ).first()
    if not p:
        raise HTTPException(404, f"Persona {persona_id} no encontrada")
    huellas = (
        db.query(Huella)
        .filter(Huella.persona_id == p.id, Huella.inquilino_id == tenant.id)
        .order_by(Huella.fecha_creacion.desc(), Huella.id.desc())
        .all()
    )
    return PersonaDetalle(
        id=p.id, documento=p.documento, nombres=p.nombres,
        apellidos=p.apellidos, metadatos=p.metadatos, fecha_creacion=p.fecha_creacion,
        huellas=[HuellaMinOut(
            id=h.id, mano=h.mano, dedo=h.dedo, etapa=h.etapa,
            proceso_id=external_process_id(db.get(Proceso, h.proceso_id)) if h.proceso_id else None,
            estado_consistencia=h.estado_consistencia, es_referencia=h.es_referencia,
            fecha_creacion=h.fecha_creacion,
        ) for h in huellas],
    )


@router.put("/persons/{persona_id}", response_model=PersonaOut)
def update_persona(
    request: Request,
    persona_id: int,
    body: PersonaUpdate,
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Actualiza nombres/apellidos/metadatos de una persona."""
    p = db.query(Persona).filter(
        Persona.id == persona_id, Persona.inquilino_id == tenant.id,
    ).first()
    if not p:
        raise HTTPException(404, f"Persona {persona_id} no encontrada")
    if body.nombres is not None:
        p.nombres = body.nombres
    if body.apellidos is not None:
        p.apellidos = body.apellidos
    if body.metadatos is not None:
        p.metadatos = body.metadatos
    db.commit()
    db.refresh(p)
    ip, ua, rid = _audit_ctx(request)
    audit.log_event(db, tenant_id=tenant.id, actor=tenant.nombre, endpoint=f"/v2/persons/{persona_id}", accion="actualizar_persona", persona_id=p.id, ip=ip, agente_usuario=ua, request_id=rid, metadatos={"documento": p.documento})
    db.commit()
    return PersonaOut(
        id=p.id, documento=p.documento, nombres=p.nombres,
        apellidos=p.apellidos, metadatos=p.metadatos, fecha_creacion=p.fecha_creacion,
    )


@router.delete("/persons/{persona_id}")
def delete_persona(
    request: Request,
    persona_id: int,
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Elimina una persona y todo su historial (huellas, referencias, inscripciones)."""
    p = db.query(Persona).filter(
        Persona.id == persona_id, Persona.inquilino_id == tenant.id,
    ).first()
    if not p:
        raise HTTPException(404, f"Persona {persona_id} no encontrada")

    from .exam_models import ExamAssignment, ExamAttempt, ExamAttendance
    for model in (ExamAssignment, ExamAttempt, ExamAttendance):
        if db.query(model).filter_by(inquilino_id=tenant.id, persona_id=persona_id).first():
            raise HTTPException(409, "No se puede eliminar: la persona tiene distribución, asistencia o evidencias de examen que deben conservarse.")

    # Desvincular auditoría (se conserva el registro histórico sin FKs colgantes)
    huella_ids = [
        hid for (hid,) in db.query(Huella.id).filter(
            Huella.persona_id == p.id, Huella.inquilino_id == tenant.id,
        ).all()
    ]
    db.query(RegistroVerificacion).filter(
        RegistroVerificacion.persona_id == p.id,
    ).update({RegistroVerificacion.persona_id: None}, synchronize_session=False)
    db.query(RegistroVerificacion).filter(
        RegistroVerificacion.candidato_persona_id == p.id,
    ).update({RegistroVerificacion.candidato_persona_id: None}, synchronize_session=False)
    if huella_ids:
        db.query(RegistroVerificacion).filter(
            RegistroVerificacion.huella_entrada_id.in_(huella_ids),
        ).update({RegistroVerificacion.huella_entrada_id: None}, synchronize_session=False)

    procesos_ids = [
        pid for (pid,) in db.query(Huella.proceso_id).filter(
            Huella.persona_id == p.id, Huella.inquilino_id == tenant.id,
            Huella.proceso_id.isnot(None),
        ).distinct()
    ]

    db.query(HuellaReferencia).filter(
        HuellaReferencia.persona_id == p.id, HuellaReferencia.inquilino_id == tenant.id,
    ).delete()
    db.query(Huella).filter(
        Huella.persona_id == p.id, Huella.inquilino_id == tenant.id,
    ).delete()
    db.query(Inscripcion).filter(
        Inscripcion.persona_id == p.id, Inscripcion.inquilino_id == tenant.id,
    ).delete()
    db.delete(p)
    db.commit()

    # Borrar imágenes del disco
    try:
        base = Path(settings.STORAGE_DIR)
        if not base.is_absolute():
            base = (Path(__file__).resolve().parent.parent / base).resolve()
        persona_dir = base / str(tenant.id) / str(p.id)
        if persona_dir.exists():
            import shutil
            shutil.rmtree(persona_dir, ignore_errors=True)
    except Exception as e:
        logger.warning("No se pudo borrar imágenes en disco para persona %s: %s", p.id, e)

    # Invalidar cachés de los procesos afectados (Redis + memoria SourceAFIS)
    for pid in procesos_ids:
        cache.clear_process_cache(tenant.id, pid)
    fingerprint.clear_cache()

    ip, ua, rid = _audit_ctx(request)
    # persona_id se omite: la persona ya no existe (evita FK); el DNI queda en metadatos
    audit.log_event(db, tenant_id=tenant.id, actor=tenant.nombre, endpoint=f"/v2/persons/{persona_id}", accion="eliminar_persona", ip=ip, agente_usuario=ua, request_id=rid, metadatos={"documento": p.documento, "huellas_eliminadas": len(huella_ids), "inscripciones_eliminadas": True})
    db.commit()

    return {"ok": True, "persona_id": persona_id}


# ─── Gestión por proceso: postulantes con huellas ──────────────────────────
@router.get("/processes/{proceso_id}/postulantes")
def list_proceso_postulantes(
    proceso_id: int,
    limit: int = Query(50, le=500),
    offset: int = Query(0, ge=0),
    estado: str | None = Query(None, description="filtrar por estado_consistencia de huella si se quiere"),
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Lista postulantes (inscripciones) de un proceso con resumen de huellas/foto para gestión."""
    proceso = db.query(Proceso).filter(Proceso.codigo == str(proceso_id), Proceso.inquilino_id == tenant.id).first()
    if not proceso:
        raise HTTPException(404, f"Proceso {proceso_id} no encontrado")
    proceso_local = proceso.id
    fingerprint_summary = db.query(
        Huella.persona_id.label("persona_id"),
        func.count(Huella.id).label("total"),
        func.sum(case((Huella.estado_consistencia == "consistente", 1), else_=0)).label("consistentes"),
        func.sum(case((Huella.estado_consistencia == "observado", 1), else_=0)).label("observadas"),
    ).filter(
        Huella.inquilino_id == tenant.id, Huella.proceso_id == proceso_local,
    ).group_by(Huella.persona_id).subquery()

    photo_person_ids = set()
    try:
        photo_root = Path(settings.STORAGE_DIR) / str(tenant.id)
        if photo_root.is_dir():
            for folder in photo_root.iterdir():
                if not folder.is_dir():
                    continue
                try:
                    person_id = int(folder.name)
                    if next(folder.iterdir(), None) is not None:
                        photo_person_ids.add(person_id)
                except (ValueError, OSError):
                    continue
    except OSError:
        pass

    q = db.query(
        Inscripcion, Persona, fingerprint_summary.c.total,
        fingerprint_summary.c.consistentes, fingerprint_summary.c.observadas,
    ).join(Persona, Inscripcion.persona_id == Persona.id).outerjoin(
        fingerprint_summary, fingerprint_summary.c.persona_id == Persona.id,
    ).filter(
        Inscripcion.inquilino_id == tenant.id, Inscripcion.proceso_id == proceso_local,
    )
    evidence = fingerprint_summary.c.persona_id.isnot(None)
    if photo_person_ids:
        evidence = or_(evidence, Persona.id.in_(photo_person_ids))
    q = q.filter(evidence)
    total = q.order_by(None).count()
    rows = q.order_by(Inscripcion.fecha_creacion.desc()).offset(offset).limit(limit).all()
    page_person_ids = [pers.id for _, pers, *_ in rows]
    fingerprints = db.query(Huella).filter(
        Huella.inquilino_id == tenant.id, Huella.proceso_id == proceso_local,
        Huella.persona_id.in_(page_person_ids),
    ).all() if page_person_ids else []
    fingerprints_by_person = {}
    for fingerprint in fingerprints:
        fingerprints_by_person.setdefault(fingerprint.persona_id, []).append(fingerprint)
    data = []
    for insc, pers, huellas_total, huellas_consistentes, huellas_observadas in rows:
        huellas = fingerprints_by_person.get(pers.id, [])
        tiene_foto = pers.id in photo_person_ids
        data.append({
            "persona_id": pers.id,
            "documento": pers.documento,
            "nombres": pers.nombres,
            "apellidos": pers.apellidos,
            "proceso_id": external_process_id(proceso),
            "etapa": insc.etapa,
            "estado_inscripcion": insc.estado,
            "huellas_total": int(huellas_total or 0),
            "huellas_consistentes": int(huellas_consistentes or 0),
            "huellas_observadas": int(huellas_observadas or 0),
            "huellas_por_dedo": [{"mano": h.mano, "dedo": h.dedo, "estado": h.estado_consistencia} for h in huellas],
            "tiene_foto": tiene_foto,
            "fecha_inscripcion": insc.fecha_creacion,
        })
    return {"total": total, "proceso_id": external_process_id(proceso), "data": data}


# ─── Sincronización offline (pull incremental + push batch) ──────────────────

@router.get("/sync")
def sync_pull(
    request: Request,
    since: str | None = Query(None, description="Cursor ISO8601 de la última sincronización"),
    limit: int = Query(500, le=2000),
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Pull incremental para clientes offline: procesos, personas y huellas
    creadas o modificadas desde el cursor (fecha_actualizacion), incluyendo
    plantilla y firma descifradas para matching local (SourceAFIS es
    interoperable entre Java y .NET en la misma versión). El cliente persiste
    el cursor devuelto y lo envía en la siguiente sincronización."""
    since_dt = None
    if since:
        try:
            since_dt = datetime.fromisoformat(since.replace("Z", "+00:00"))
        except ValueError:
            raise HTTPException(400, "Formato de 'since' inválido, use ISO8601")
        if since_dt.tzinfo is None:
            since_dt = since_dt.replace(tzinfo=timezone.utc)

    q_procesos = db.query(Proceso).filter(Proceso.inquilino_id == tenant.id)
    q_personas = db.query(Persona).filter(Persona.inquilino_id == tenant.id)
    q_huellas = (
        db.query(Huella, Persona.documento)
        .join(Persona, Huella.persona_id == Persona.id)
        .filter(Huella.inquilino_id == tenant.id)
    )
    if since_dt is not None:
        q_procesos = q_procesos.filter(Proceso.fecha_actualizacion > since_dt)
        q_personas = q_personas.filter(Persona.fecha_actualizacion > since_dt)
        q_huellas = q_huellas.filter(Huella.fecha_actualizacion > since_dt)

    procesos_rows = q_procesos.order_by(Proceso.fecha_actualizacion.asc()).limit(limit).all()
    personas_rows = q_personas.order_by(Persona.fecha_actualizacion.asc()).limit(limit).all()
    huellas_rows = q_huellas.order_by(Huella.fecha_actualizacion.asc()).limit(limit).all()

    fechas = [r.fecha_actualizacion for r in procesos_rows]
    fechas += [r.fecha_actualizacion for r in personas_rows]
    fechas += [r.fecha_actualizacion for r, _ in huellas_rows]
    cursor = max(fechas).isoformat() if fechas else (since or datetime.now(timezone.utc).isoformat())

    ip, ua, rid = _audit_ctx(request)
    audit.log_event(
        db, tenant_id=tenant.id, actor=tenant.nombre, endpoint="/v2/sync",
        accion="sync_pull", ip=ip, agente_usuario=ua, request_id=rid,
        metadatos={
            "procesos": len(procesos_rows), "personas": len(personas_rows),
            "huellas": len(huellas_rows), "since": since,
        },
    )
    db.commit()

    return {
        "cursor": cursor,
        "procesos": [
            {"id": external_process_id(p), "codigo": p.codigo, "nombre": p.nombre, "estado": p.estado,
             "fecha_actualizacion": p.fecha_actualizacion.isoformat()}
            for p in procesos_rows
        ],
        "personas": [
            {"id": p.id, "documento": p.documento, "nombres": p.nombres, "apellidos": p.apellidos,
             "fecha_actualizacion": p.fecha_actualizacion.isoformat()}
            for p in personas_rows
        ],
        "huellas": [
            {"id": h.id, "persona_id": h.persona_id, "documento": documento,
             "proceso_id": external_process_id(db.get(Proceso, h.proceso_id)) if h.proceso_id else None,
             "etapa": h.etapa, "mano": h.mano, "dedo": h.dedo,
             "estado_consistencia": h.estado_consistencia, "es_referencia": h.es_referencia,
             "plantilla_b64": h.plantilla_b64, "firma": h.firma,
             "fecha_actualizacion": h.fecha_actualizacion.isoformat()}
            for h, documento in huellas_rows
        ],
    }


@router.post("/sync/enrollments")
def sync_push_enrollments(
    request: Request,
    body: SyncEnrollmentsRequest,
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Push batch de enrolamientos capturados offline (cola outbox del cliente).
    Idempotente por client_uuid: los reintentos de red nunca duplican. Cada item
    pasa por TODAS las reglas del enroll (consistencia, una_huella_por_dedo,
    observaciones); un item con error no aborta el resto del lote."""
    cfg = get_tenant_config(tenant)
    resultados = []
    creados = duplicados = errores = 0

    for item in body.items:
        try:
            # 1) Idempotencia por client_uuid (reenvíos tras fallo de red)
            existente = db.query(Huella).filter(
                Huella.inquilino_id == tenant.id,
                Huella.client_uuid == item.client_uuid,
            ).first()
            if existente:
                duplicados += 1
                resultados.append({
                    "client_uuid": item.client_uuid, "status": "duplicate",
                    "huella_id": existente.id, "persona_id": existente.persona_id,
                    "estado_consistencia": existente.estado_consistencia,
                    "motivo_observacion": existente.motivo_observacion,
                })
                continue

            # 2) Imagen y plantilla (mismas validaciones que /v2/enroll)
            try:
                data = base64.b64decode(item.imagen_b64, validate=True)
            except (ValueError, binascii.Error) as exc:
                raise HTTPException(400, f"imagen_b64 inválida: {exc}") from exc
            validate_file(tenant, data)
            template_b64 = extract_template(data, cfg["dpi_defecto"])
            firma = compute_signature(template_b64)

            # 3) Pipeline completo de enrolamiento (reglas del tenant)
            r = _enroll_core(
                db, tenant, request, audit_endpoint="/v2/sync/enrollments",
                documento=item.documento, nombres=item.nombres, apellidos=item.apellidos,
                proceso_id=item.proceso_id, etapa=item.etapa, mano=item.mano, dedo=item.dedo,
                template_b64=template_b64, firma=firma, raw_bytes=data,
                imagen_b64=item.imagen_b64, bloquear=item.bloquear, observar=item.observar,
                client_uuid=item.client_uuid,
            )
            if r["idempotente"]:
                # Misma firma que una huella ya registrada: no se duplica
                db.rollback()
                duplicados += 1
                status = "duplicate"
            else:
                creados += 1
                status = "created"
            resultados.append({
                "client_uuid": item.client_uuid, "status": status,
                "persona_id": r["persona_id"], "inscripcion_id": r["inscripcion_id"],
                "estado": r["estado"], "estado_consistencia": r["estado_consistencia"],
                "huella_id": r["huella_id"], "puntaje_consistencia": r["puntaje_consistencia"],
                "motivo_observacion": r["motivo_observacion"],
            })
        except HTTPException as exc:
            db.rollback()
            errores += 1
            resultados.append({
                "client_uuid": item.client_uuid, "status": "error",
                "http_code": exc.status_code, "error": str(exc.detail),
            })
        except Exception as exc:  # noqa: BLE001
            db.rollback()
            errores += 1
            resultados.append({
                "client_uuid": item.client_uuid, "status": "error",
                "http_code": 500, "error": f"Error inesperado: {exc}",
            })

    ip, ua, rid = _audit_ctx(request)
    audit.log_event(
        db, tenant_id=tenant.id, actor=tenant.nombre, endpoint="/v2/sync/enrollments",
        accion="sync_push", ip=ip, agente_usuario=ua, request_id=rid,
        metadatos={
            "total": len(body.items), "creados": creados,
            "duplicados": duplicados, "errores": errores,
        },
    )
    db.commit()

    return {
        "total": len(body.items),
        "creados": creados,
        "duplicados": duplicados,
        "errores": errores,
        "resultados": resultados,
    }


# ─── Admin: tenants ──────────────────────────────────────────────────────────

@router.post("/admin/tenants", response_model=TenantCreated)
def admin_create_tenant(
    request: Request,
    body: TenantCreate,
    _: None = Depends(get_admin),
    db: Session = Depends(get_db),
):
    """Crea un inquilino y genera su API key (se devuelve solo una vez)."""
    api_key = secrets.token_urlsafe(32)
    cfg = tenant_defaults()
    if body.configuracion:
        cfg.update(body.configuracion)

    tenant = Inquilino(
        nombre=body.nombre,
        clave_api_hash=hash_api_key(api_key),
        activo=body.activo,
        configuracion=cfg,
    )
    db.add(tenant)
    db.commit()
    db.refresh(tenant)
    ip, ua, rid = _audit_ctx(request)
    audit.log_event(db, tenant_id=tenant.id, actor="admin", endpoint="/v2/admin/tenants", accion="crear_tenant", ip=ip, agente_usuario=ua, request_id=rid, metadatos={"nombre": tenant.nombre})
    db.commit()
    return TenantCreated(id=tenant.id, nombre=tenant.nombre, api_key=api_key)


@router.get("/admin/tenants", response_model=TenantListResponse)
def list_tenants(
    activo: bool | None = Query(None),
    limit: int = Query(50, le=500),
    offset: int = Query(0, ge=0),
    _: None = Depends(get_admin),
    db: Session = Depends(get_db),
):
    """Lista todos los inquilinos del sistema con paginación."""
    query = db.query(Inquilino)
    if activo is not None:
        query = query.filter(Inquilino.activo == activo)
    total = query.count()
    rows = query.order_by(Inquilino.id.desc()).limit(limit).offset(offset).all()
    return TenantListResponse(
        total=total,
        data=[TenantOut(
            id=t.id, nombre=t.nombre, activo=t.activo,
            configuracion=t.configuracion, fecha_creacion=t.fecha_creacion,
        ) for t in rows],
    )


@router.get("/admin/tenants/{tenant_id}", response_model=TenantOut)
def get_tenant_by_id(
    tenant_id: int,
    _: None = Depends(get_admin),
    db: Session = Depends(get_db),
):
    """Detalle de un inquilino."""
    t = db.query(Inquilino).filter(Inquilino.id == tenant_id).first()
    if not t:
        raise HTTPException(404, f"Inquilino {tenant_id} no encontrado")
    return TenantOut(
        id=t.id, nombre=t.nombre, activo=t.activo,
        configuracion=t.configuracion, fecha_creacion=t.fecha_creacion,
    )


@router.put("/admin/tenants/{tenant_id}", response_model=TenantOut)
def update_tenant(
    tenant_id: int,
    body: TenantUpdate,
    request: Request,
    _: None = Depends(get_admin),
    db: Session = Depends(get_db),
):
    """Actualiza nombre, estado activo o configuración de un inquilino."""
    t = db.query(Inquilino).filter(Inquilino.id == tenant_id).first()
    if not t:
        raise HTTPException(404, f"Inquilino {tenant_id} no encontrado")

    if body.nombre is not None:
        t.nombre = body.nombre
    if body.activo is not None:
        t.activo = body.activo
    if body.configuracion is not None:
        cfg = tenant_defaults()
        cfg.update(body.configuracion)
        t.configuracion = cfg

    ip, ua, rid = _audit_ctx(request)
    audit.log_event(
        db, tenant_id=t.id, actor="admin",
        endpoint=f"/v2/admin/tenants/{tenant_id}", accion="actualizar_tenant",
        ip=ip, agente_usuario=ua, request_id=rid,
        metadatos={
            "nombre": t.nombre,
            "activo": t.activo,
            "campos": [k for k, v in body.model_dump().items() if v is not None],
        },
    )
    db.commit()
    db.refresh(t)
    return TenantOut(
        id=t.id, nombre=t.nombre, activo=t.activo,
        configuracion=t.configuracion, fecha_creacion=t.fecha_creacion,
    )


@router.delete("/admin/tenants/{tenant_id}")
def deactivate_tenant(
    tenant_id: int,
    request: Request,
    _: None = Depends(get_admin),
    db: Session = Depends(get_db),
):
    """Desactiva un inquilino (soft delete — no borra datos, solo marca activo=False)."""
    t = db.query(Inquilino).filter(Inquilino.id == tenant_id).first()
    if not t:
        raise HTTPException(404, f"Inquilino {tenant_id} no encontrado")
    t.activo = False
    ip, ua, rid = _audit_ctx(request)
    audit.log_event(
        db, tenant_id=t.id, actor="admin",
        endpoint=f"/v2/admin/tenants/{tenant_id}", accion="desactivar_tenant",
        ip=ip, agente_usuario=ua, request_id=rid,
        metadatos={"nombre": t.nombre},
    )
    db.commit()
    return {"mensaje": f"Inquilino {tenant_id} desactivado"}


@router.post("/admin/tenants/{tenant_id}/regenerate-key", response_model=TenantCreated)
def regenerate_api_key(
    tenant_id: int,
    request: Request,
    _: None = Depends(get_admin),
    db: Session = Depends(get_db),
):
    """Genera una nueva API key para un inquilino. La key anterior deja de funcionar inmediatamente."""
    t = db.query(Inquilino).filter(Inquilino.id == tenant_id).first()
    if not t:
        raise HTTPException(404, f"Inquilino {tenant_id} no encontrado")

    api_key = secrets.token_urlsafe(32)
    t.clave_api_hash = hash_api_key(api_key)
    ip, ua, rid = _audit_ctx(request)
    # Nunca se registra la API key (ni la nueva ni el hash) en auditoría
    audit.log_event(
        db, tenant_id=t.id, actor="admin",
        endpoint=f"/v2/admin/tenants/{tenant_id}/regenerate-key", accion="regenerar_api_key",
        ip=ip, agente_usuario=ua, request_id=rid,
        metadatos={"nombre": t.nombre},
    )
    db.commit()
    return TenantCreated(id=t.id, nombre=t.nombre, api_key=api_key)


@router.get("/admin/tenants/{tenant_id}/processes", response_model=list[ProcessAdminOut])
def list_tenant_processes(
    tenant_id: int,
    _: None = Depends(get_admin),
    db: Session = Depends(get_db),
):
    """Lista los procesos de un inquilino específico."""
    t = db.query(Inquilino).filter(Inquilino.id == tenant_id).first()
    if not t:
        raise HTTPException(404, f"Inquilino {tenant_id} no encontrado")
    rows = db.query(Proceso).filter(Proceso.inquilino_id == tenant_id).order_by(Proceso.id.desc()).all()
    return [ProcessAdminOut(
        id=external_process_id(p), inquilino_id=p.inquilino_id, codigo=p.codigo,
        nombre=p.nombre, estado=p.estado,
    ) for p in rows]


# ─── Admin: procesos ─────────────────────────────────────────────────────────

@router.post("/admin/processes", response_model=ProcessAdminOut)
def create_process(
    body: ProcessAdminCreate,
    _: None = Depends(get_admin),
    db: Session = Depends(get_db),
):
    """Crea un proceso para un inquilino."""
    canonical_process_code(body.codigo)
    tenant = db.query(Inquilino).filter(Inquilino.id == body.inquilino_id).first()
    if not tenant:
        raise HTTPException(404, f"Inquilino {body.inquilino_id} no encontrado")
    proceso = Proceso(
        inquilino_id=body.inquilino_id,
        codigo=body.codigo,
        nombre=body.nombre,
        estado=body.estado,
        ttl_cache=body.ttl_cache,
    )
    db.add(proceso)
    db.commit()
    db.refresh(proceso)
    return ProcessAdminOut(
        id=external_process_id(proceso), inquilino_id=proceso.inquilino_id,
        codigo=proceso.codigo, nombre=proceso.nombre, estado=proceso.estado,
    )


@router.get("/admin/processes", response_model=list[ProcessAdminOut])
def list_all_processes(
    inquilino_id: int | None = Query(None),
    estado: str | None = Query(None),
    _: None = Depends(get_admin),
    db: Session = Depends(get_db),
):
    """Lista procesos, opcionalmente filtrados por inquilino y/o estado."""
    query = db.query(Proceso)
    if inquilino_id is not None:
        query = query.filter(Proceso.inquilino_id == inquilino_id)
    if estado:
        query = query.filter(Proceso.estado == estado)
    rows = query.order_by(Proceso.id.desc()).all()
    return [ProcessAdminOut(
        id=external_process_id(p), inquilino_id=p.inquilino_id, codigo=p.codigo,
        nombre=p.nombre, estado=p.estado,
    ) for p in rows]


@router.put("/admin/processes/{process_id}", response_model=ProcessAdminOut)
def update_process(
    process_id: int,
    body: ProcessAdminUpdate,
    request: Request,
    _: None = Depends(get_admin),
    db: Session = Depends(get_db),
):
    """Actualiza nombre, estado o TTL de caché de un proceso."""
    p = db.query(Proceso).filter(Proceso.codigo == str(process_id)).first()
    if not p:
        raise HTTPException(404, f"Proceso {process_id} no encontrado")

    if body.nombre is not None:
        p.nombre = body.nombre
    if body.estado is not None:
        p.estado = body.estado
    if body.ttl_cache is not None:
        p.ttl_cache = body.ttl_cache

    ip, ua, rid = _audit_ctx(request)
    audit.log_event(
        db, tenant_id=p.inquilino_id, actor="admin",
        endpoint=f"/v2/admin/processes/{process_id}", accion="actualizar_proceso",
        ip=ip, agente_usuario=ua, request_id=rid,
        metadatos={
            "codigo": p.codigo,
            "nombre": p.nombre,
            "estado": p.estado,
            "campos": [k for k, v in body.model_dump().items() if v is not None],
        },
    )
    db.commit()
    db.refresh(p)
    return ProcessAdminOut(
        id=external_process_id(p), inquilino_id=p.inquilino_id,
        codigo=p.codigo, nombre=p.nombre, estado=p.estado,
    )


# ─── Admin: verificación global a través de todos los tenants ─────────────────

@router.post("/admin/verify-1n", response_model=Verify1NResponse)
async def admin_verify_1n(
    request: Request,
    inquilino_id: int | None = Form(None),
    mano: str | None = Form(None),
    etapa: str | None = Form(None),
    huella: UploadFile = File(...),
    _: None = Depends(get_admin),
    db: Session = Depends(get_db),
):
    """Verificación 1:N global a través de TODOS los tenants. Solo X-Admin-Key.
    Filtros opcionales: inquilino_id, mano, etapa."""
    threshold = settings.DEFAULT_MATCH_THRESHOLD
    template_b64, _ = await _huella_a_template_admin(huella)

    result = matcher.verify_1_n_admin(
        db, template_b64, threshold,
        inquilino_id=inquilino_id, mano=mano, etapa=etapa,
    )

    ip, ua = _client_info(request)
    audit.log_verification(
        db, tenant_id=0, actor="admin",
        endpoint="/v2/admin/verify-1n", accion="identificar_1n_admin",
        candidato_persona_id=result.get("persona_id"),
        alcance="global_todos_tenants",
        coincidio=result["matched"],
        puntaje=result["score"],
        ip=ip, agente_usuario=ua, request_id=_request_id(request),
        metadatos={"inquilino_id": inquilino_id, "mano": mano, "etapa": etapa},
    )
    db.commit()

    return Verify1NResponse(
        matched=result["matched"],
        persona_id=result.get("persona_id"),
        score=result["score"],
        candidatos=[CandidatoMatch(**c) for c in result.get("candidatos", [])],
    )


async def _huella_a_template_admin(f: UploadFile) -> tuple[str, str]:
    """Valida y extrae plantilla sin necesidad de tenant (usa defaults del sistema)."""
    data = await f.read()
    if not data:
        raise HTTPException(400, f"Archivo de huella vacío: {f.filename}")
    # Validación con límites del sistema (10MB, mimes por defecto)
    from .services.fingerprint import extract_template
    if len(data) > 10 * 1024 * 1024:
        raise HTTPException(413, "El archivo excede 10MB")
    # Detección mínima de MIME igual que validate_file
    tpl = extract_template(data, settings.DEFAULT_DPI)
    return tpl, base64.b64encode(data).decode("utf-8")


@router.get("/auditoria")
def list_auditoria_tenant(
    accion: str | None = Query(None),
    limit: int = Query(50, le=500),
    offset: int = Query(0, ge=0),
    tenant: Inquilino = Depends(get_tenant),
    db: Session = Depends(get_db),
):
    """Auditoría del tenant (X-API-Key). Ve solo sus logs."""
    from datetime import datetime
    q = db.query(RegistroVerificacion).filter(RegistroVerificacion.inquilino_id == tenant.id)
    if accion:
        q = q.filter(RegistroVerificacion.accion == accion)
    total = q.count()
    rows = q.order_by(RegistroVerificacion.fecha.desc()).limit(limit).offset(offset).all()
    return {"total": total, "data": [{"id": r.id, "accion": r.accion, "actor": r.actor, "persona_id": r.persona_id, "endpoint": r.endpoint, "ip": r.ip, "fecha": r.fecha, "metadatos": r.metadatos} for r in rows]}

@router.get("/admin/auditoria")
def list_auditoria(
    inquilino_id: int | None = Query(None),
    accion: str | None = Query(None),
    desde: str | None = Query(None),
    hasta: str | None = Query(None),
    limit: int = Query(50, le=500),
    offset: int = Query(0, ge=0),
    _: None = Depends(get_admin),
    db: Session = Depends(get_db),
):
    """Consulta la auditoría con filtros opcionales. Solo X-Admin-Key."""
    from datetime import datetime

    from .models import RegistroVerificacion

    q = db.query(RegistroVerificacion)
    if inquilino_id is not None:
        q = q.filter(RegistroVerificacion.inquilino_id == inquilino_id)
    if accion:
        q = q.filter(RegistroVerificacion.accion == accion)
    if desde:
        try:
            dt = datetime.fromisoformat(desde)
            q = q.filter(RegistroVerificacion.fecha >= dt)
        except ValueError:
            raise HTTPException(400, "Formato de 'desde' inválido, use ISO8601")
    if hasta:
        try:
            dt = datetime.fromisoformat(hasta)
            q = q.filter(RegistroVerificacion.fecha <= dt)
        except ValueError:
            raise HTTPException(400, "Formato de 'hasta' inválido, use ISO8601")
    total = q.count()
    rows = q.order_by(RegistroVerificacion.fecha.desc()).limit(limit).offset(offset).all()
    return {
        "total": total,
        "data": [
            {
                "id": r.id,
                "inquilino_id": r.inquilino_id,
                "actor": r.actor,
                "endpoint": r.endpoint,
                "accion": r.accion,
                "persona_id": r.persona_id,
                "candidato_persona_id": r.candidato_persona_id,
                "coincidio": r.coincidio,
                "puntaje": r.puntaje,
                "alcance": r.alcance,
                "ip": r.ip,
                "request_id": r.request_id,
                "metadatos": r.metadatos,
                "fecha": r.fecha,
            }
            for r in rows
        ],
    }
