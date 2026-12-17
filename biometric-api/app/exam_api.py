"""API del día de examen: autenticación real, Excel, puerta y biometría."""
import base64
import binascii
import io
import json
import os
import re
import threading
import time
from datetime import datetime, timezone
from pathlib import Path
from tempfile import NamedTemporaryFile
import urllib.parse
import urllib.request
from uuid import UUID, uuid4
from zipfile import ZIP_DEFLATED, ZipFile
from PIL import Image, ImageOps

from fastapi import APIRouter, Depends, File, Form, Header, HTTPException, Query, Request, UploadFile
from fastapi.responses import FileResponse, Response
from pydantic import BaseModel, Field
from sqlalchemy import case, distinct, func, or_
from sqlalchemy.orm import Session, load_only
from starlette.background import BackgroundTask

from .db import get_db, SessionLocal
from .config import settings
from .exam_auth import create_session, exam_admin, exam_user, remote_json, exchange_session
from .services.capture_storage import exam_capture_b64, save_exam_capture
from .exam_models import AdmissionStatus, ExamAssignment, ExamAttempt, ExamAttendance
from .models import Huella, Inquilino, Inscripcion, Persona, Proceso
from .security import _get_redis, get_tenant, validate_file
from .services.exam_import import read_xlsx
from .services import exam_day as service
from .services import audit
from .services.process_ids import local_process_id
from .services.stages import capture_type

router = APIRouter(prefix="/v2/exam", tags=["Examen"])

_media_jobs: dict[str, dict] = {}
_media_jobs_lock = threading.Lock()


def _run_media_export_job(job_id: str, pid: int, actor: dict):
    """Prepara el ZIP fuera de la solicitud que inició la exportación."""
    from starlette.requests import Request

    db = SessionLocal()
    try:
        scope = {"type": "http", "method": "GET", "path": f"/v2/exam/{pid}/media-export",
                 "headers": [], "client": ("127.0.0.1", 0), "server": ("localhost", 80),
                 "scheme": "http", "query_string": b"", "root_path": ""}
        response = export_process_media(pid, Request(scope), actor, db)
        disposition = response.headers.get("content-disposition", "")
        match = re.search(r'filename="?([^";]+)', disposition)
        with _media_jobs_lock:
            _media_jobs[job_id].update(status="ready", path=response.path,
                                       filename=match.group(1).strip() if match else Path(response.path).name)
    except Exception as exc:
        with _media_jobs_lock:
            _media_jobs[job_id].update(status="error", error=str(exc)[:500])
    finally:
        db.close()


def login_tenant(request: Request, db: Session):
    key = request.headers.get("X-API-Key")
    if key:
        return get_tenant(request, key, db), False
    tid = settings.PORTAL_TENANT_ID
    tenant = db.get(Inquilino, tid) if tid else None
    if not tenant or not tenant.activo:
        raise HTTPException(503, "El acceso del escritorio no está configurado en este servidor.")
    client = request.client.host if request.client else "unknown"
    throttle = f"desktop:login:{client}"
    count = _get_redis().eval(
        "local n=redis.call('INCR',KEYS[1]); if n==1 then redis.call('EXPIRE',KEYS[1],60) end; return n",
        1, throttle)
    if count > 20:
        raise HTTPException(429, "Espera un minuto antes de volver a iniciar sesión.")
    return tenant, True


@router.post("/login")
def login(request: Request, email: str = Form(..., max_length=254), password: str = Form(..., max_length=256),
          db: Session = Depends(get_db)):
    tenant, desktop = login_tenant(request, db)
    response = remote_json("/api/login", form={"email": email.strip(), "password": password})
    if not isinstance(response, dict) or response.get("status") is not True:
        raise HTTPException(401, "Admisión no pudo iniciar sesión con ese correo y contraseña.")
    response["exam_token"] = create_session(tenant.id, response, desktop=desktop)
    return response


@router.post("/session")
def session(request: Request, authorization: str = Header(""), db: Session = Depends(get_db)):
    if not authorization.startswith("Bearer "):
        raise HTTPException(401, "Inicie sesión nuevamente.")
    tenant, desktop = login_tenant(request, db)
    return {"exam_token": exchange_session(tenant.id, authorization[7:], desktop=desktop)}


def actor_name(actor):
    return actor["email"] or actor["name"]


def valid_dni(dni):
    if not re.fullmatch(r"[0-9]{8}", dni):
        raise HTTPException(422, "Ingrese un DNI de ocho dígitos.")


def scoped_person(db, tid, pid, dni):
    valid_dni(dni)
    service.process(db, tid, pid)
    person = db.query(Persona).filter_by(inquilino_id=tid, documento=dni).first()
    if person is None or not service.eligible_persons(db, tid, pid).filter(Persona.id == person.id).first():
        raise HTTPException(409, "El DNI no está inscrito en este proceso.")
    return person


def media_extension(data: bytes) -> str | None:
    if data.startswith(b"\xff\xd8\xff"):
        return "jpg"
    if data.startswith(b"\x89PNG\r\n\x1a\n"):
        return "png"
    if data.startswith(b"BM"):
        return "bmp"
    if data.startswith(b"RIFF") and data[8:12] == b"WEBP":
        return "webp"
    return None


def photo_bytes(value) -> bytes | None:
    """Decodifica una foto institucional o descarga una URL permitida."""
    if isinstance(value, dict):
        for key in ("foto_b64", "imagen_b64", "base64", "foto", "foto_url",
                    "ruta_foto_recortada", "url", "ruta"):
            if key in value:
                found = photo_bytes(value[key])
                if found:
                    return found
        return None
    if not isinstance(value, str) or not value.strip():
        return None
    value = value.strip()
    if value.startswith("https://"):
        encoded = fetch_photo(value)
        if not encoded:
            return None
        try:
            return base64.b64decode(encoded, validate=True)
        except (ValueError, binascii.Error):
            return None
    if value.startswith("data:image/") and "," in value:
        value = value.split(",", 1)[1]
    try:
        image = base64.b64decode("".join(value.split()), validate=True)
    except (ValueError, binascii.Error):
        return None
    if len(image) > 3 * 1024 * 1024:
        return None
    return image if media_extension(image) else None


def find_photo_value(data):
    if isinstance(data, dict):
        for key, value in data.items():
            normalized = re.sub(r"[^a-z0-9]", "", key.lower())
            photo_field = (normalized in {"foto", "fotoarchivo", "fotoimagen", "fotob64", "fotourl",
                                           "fotografia", "imagenfoto", "imagendocumento", "rutafotorecortada"}
                           or ("foto" in normalized and not normalized.endswith("id")))
            if photo_field and isinstance(value, (str, dict)) and value:
                return value
        for value in data.values():
            found = find_photo_value(value)
            if found:
                return found
    elif isinstance(data, list):
        for value in data:
            found = find_photo_value(value)
            if found:
                return found
    return None


def export_image(data: bytes, image_format: str) -> bytes | None:
    """Normaliza el formato de salida para que coincida con el nombre acordado."""
    try:
        with Image.open(io.BytesIO(data)) as source:
            image = ImageOps.exif_transpose(source)
            output = io.BytesIO()
            if image_format == "JPEG":
                if image.mode not in ("RGB", "L"):
                    image = image.convert("RGB")
                image.save(output, format="JPEG", quality=92, optimize=True)
            else:
                image.save(output, format="PNG", optimize=True)
            return output.getvalue()
    except (OSError, ValueError):
        return None


@router.post("/{pid}/media-export/jobs", status_code=202)
def start_media_export_job(pid: int, actor=Depends(exam_admin)):
    job_id = str(uuid4())
    with _media_jobs_lock:
        _media_jobs[job_id] = {"tenant_id": actor["tenant_id"], "pid": pid,
                               "status": "processing", "created": time.time()}
    threading.Thread(target=_run_media_export_job, args=(job_id, pid, actor), daemon=True).start()
    return {"job_id": job_id, "status": "processing"}


def _get_media_job(job_id: str, actor: dict):
    with _media_jobs_lock:
        job = _media_jobs.get(job_id)
        if not job or (job["status"] != "processing" and time.time() - job["created"] > 6 * 3600):
            if job:
                if job.get("path"):
                    Path(job["path"]).unlink(missing_ok=True)
                _media_jobs.pop(job_id, None)
            raise HTTPException(404, "La preparación del ZIP venció. Inicie una nueva descarga.")
        if job["tenant_id"] != actor["tenant_id"]:
            raise HTTPException(404, "No se encontró la preparación del ZIP.")
        return dict(job)


@router.get("/media-export/jobs/{job_id}")
def media_export_job_status(job_id: str, actor=Depends(exam_admin)):
    job = _get_media_job(job_id, actor)
    return {"job_id": job_id, "status": job["status"], "error": job.get("error")}


def _cleanup_media_export_job(job_id: str, path: str):
    Path(path).unlink(missing_ok=True)
    with _media_jobs_lock:
        _media_jobs.pop(job_id, None)


@router.get("/media-export/jobs/{job_id}/download")
def download_media_export_job(job_id: str, actor=Depends(exam_admin)):
    job = _get_media_job(job_id, actor)
    if job["status"] != "ready" or not Path(job["path"]).is_file():
        raise HTTPException(409, "El ZIP todavía no está listo.")
    return FileResponse(job["path"], media_type="application/zip", filename=job["filename"],
                        headers={"Cache-Control": "no-store"},
                        background=BackgroundTask(_cleanup_media_export_job, job_id, job["path"]))


@router.get("/{pid}/enrollment-fingerprints")
def export_enrollment_fingerprints(
    pid: int, request: Request, offset: int = Query(0, ge=0), limit: int = Query(100, ge=1, le=200),
    actor=Depends(exam_admin), db: Session = Depends(get_db),
):
    """Entrega imágenes originales de las últimas huellas de inscripción por mano, paginadas."""
    tenant_id = actor["tenant_id"]
    public_pid = pid
    pid = local_process_id(db, tenant_id, pid)
    service.process(db, tenant_id, pid)
    eligible = service.eligible_persons(db, tenant_id, pid).subquery()
    people_query = (db.query(Persona.id, Persona.documento)
                    .filter(Persona.inquilino_id == tenant_id, Persona.id.in_(eligible)))
    total = people_query.count()
    people = people_query.order_by(Persona.documento, Persona.id).offset(offset).limit(limit).all()
    person_ids = [person_id for person_id, _ in people]
    images: dict[int, dict[str, str]] = {person_id: {} for person_id in person_ids}
    selected_hands: dict[int, set[str]] = {person_id: set() for person_id in person_ids}
    if person_ids:
        prints = (db.query(Huella)
                  .filter(Huella.inquilino_id == tenant_id, Huella.proceso_id == pid,
                          Huella.persona_id.in_(person_ids), Huella.mano.in_(service.HANDS))
                  .options(load_only(Huella.id, Huella.persona_id, Huella.mano, Huella.etapa,
                                     Huella.fecha_creacion, Huella.imagen_b64, Huella.imagen_path))
                  .order_by(Huella.persona_id, Huella.mano, Huella.fecha_creacion.desc(), Huella.id.desc())
                  .all())
        for fingerprint in prints:
            hand = fingerprint.mano
            if hand in selected_hands[fingerprint.persona_id] or capture_type(fingerprint.etapa) != "inscripcion":
                continue
            selected_hands[fingerprint.persona_id].add(hand)
            encoded = service.image_b64(fingerprint)
            if encoded:
                images[fingerprint.persona_id][hand] = encoded

    data = [{"dni": dni, **images[person_id]} for person_id, dni in people if images[person_id]]
    audit.log_event(db, tenant_id=tenant_id, actor=actor_name(actor),
                    endpoint=f"/v2/exam/{public_pid}/enrollment-fingerprints",
                    accion="exportar_huellas_inscripcion", alcance=str(public_pid),
                    ip=request.client.host if request.client else None,
                    agente_usuario=request.headers.get("user-agent"),
                    request_id=getattr(request.state, "request_id", None),
                    metadatos={"offset": offset, "limit": limit, "postulantes": len(data)})
    db.commit()
    return {"offset": offset, "limit": limit, "total": total, "data": data}


@router.get("/{pid}/media-export")
def export_process_media(pid: int, request: Request, actor=Depends(exam_admin), db: Session = Depends(get_db)):
    """Descarga sin cifrar las fotos y las imágenes biométricas disponibles del proceso."""
    tenant_id = actor["tenant_id"]
    public_pid = pid
    pid = local_process_id(db, tenant_id, pid)
    process = service.process(db, tenant_id, pid)
    path = None
    counts = {"postulantes": 0, "fotos_postulantes": 0, "fotos_postulantes_faltantes": 0,
              "huellas_registradas": 0, "huellas_sin_imagen": 0,
              "capturas_examen": 0, "capturas_examen_sin_imagen": 0}

    try:
        with NamedTemporaryFile(suffix=".zip", delete=False) as temporary:
            path = temporary.name
        with ZipFile(path, "w", compression=ZIP_DEFLATED, compresslevel=1) as archive:
            for folder in ("huella_inscripcion", "huella_examen", "fotos"):
                archive.writestr(folder + "/", b"")
            eligible = service.eligible_persons(db, tenant_id, pid).subquery()
            candidate_query = (db.query(Persona.id, Persona.documento, ExamAssignment.foto_b64)
                               .outerjoin(ExamAssignment, (ExamAssignment.inquilino_id == tenant_id)
                                          & (ExamAssignment.proceso_id == pid)
                                          & (ExamAssignment.persona_id == Persona.id))
                               .filter(Persona.inquilino_id == tenant_id, Persona.id.in_(eligible)))
            counts["postulantes"] = candidate_query.count()

            last_id = 0
            while True:
                batch = (candidate_query.filter(Persona.id > last_id)
                         .order_by(Persona.id).limit(200).all())
                if not batch:
                    break
                last_id = batch[-1][0]
                for _, dni, stored_photo in batch:
                    photo = photo_bytes(stored_photo) if stored_photo else None
                    photo = export_image(photo, "JPEG") if photo else None
                    if photo and re.fullmatch(r"\d{8}", dni or ""):
                        archive.writestr(f"fotos/{dni}.jpg", photo)
                        counts["fotos_postulantes"] += 1
                    else:
                        counts["fotos_postulantes_faltantes"] += 1

            latest_prints = db.query(
                Huella.id.label("id"),
                func.row_number().over(
                    partition_by=(Huella.persona_id, Huella.mano),
                    order_by=(Huella.fecha_creacion.desc(), Huella.id.desc()),
                ).label("position"),
            ).filter(
                Huella.inquilino_id == tenant_id, Huella.proceso_id == pid,
                Huella.mano.in_(("derecha", "izquierda")),
            ).subquery()
            prints = (db.query(Huella, Persona.documento)
                      .join(Persona, (Persona.id == Huella.persona_id)
                            & (Persona.inquilino_id == Huella.inquilino_id))
                      .join(latest_prints, latest_prints.c.id == Huella.id)
                      .filter(latest_prints.c.position == 1)
                      .options(load_only(Huella.id, Huella.persona_id, Huella.mano,
                                         Huella.imagen_b64, Huella.imagen_path))
                      .order_by(Persona.documento).yield_per(200))
            for fingerprint, dni in prints:
                counts["huellas_registradas"] += 1
                try:
                    encoded = service.image_b64(fingerprint)
                    image = base64.b64decode(encoded, validate=True) if encoded else None
                except (ValueError, binascii.Error, OSError):
                    image = None
                hand = fingerprint.mano
                image_format = "JPEG" if hand == "derecha" else "PNG"
                image = export_image(image, image_format) if image else None
                if image and re.fullmatch(r"\d{8}", dni):
                    safe_dni = dni
                    name = (f"huella_inscripcion/{safe_dni}.jpg" if hand == "derecha"
                            else f"huella_inscripcion/{safe_dni}x.png")
                    archive.writestr(name, image)
                else:
                    counts["huellas_sin_imagen"] += 1

            latest_attempts = db.query(
                ExamAttempt.id.label("id"),
                func.row_number().over(
                    partition_by=ExamAttempt.persona_id,
                    order_by=(ExamAttempt.fecha.desc(), ExamAttempt.id.desc()),
                ).label("position"),
            ).filter(
                ExamAttempt.inquilino_id == tenant_id, ExamAttempt.proceso_id == pid,
                ExamAttempt.estado == "verificado", ExamAttempt.persona_id.isnot(None),
            ).subquery()
            attempts = (db.query(ExamAttempt, Persona.documento)
                        .outerjoin(Persona, (Persona.id == ExamAttempt.persona_id)
                                   & (Persona.inquilino_id == ExamAttempt.inquilino_id))
                        .join(latest_attempts, latest_attempts.c.id == ExamAttempt.id)
                        .filter(latest_attempts.c.position == 1)
                        .options(load_only(ExamAttempt.id, ExamAttempt.persona_id, ExamAttempt.mano,
                                           ExamAttempt.documento_declarado, ExamAttempt.captura_b64))
                        .order_by(ExamAttempt.id).yield_per(200))
            for attempt, dni in attempts:
                counts["capturas_examen"] += 1
                try:
                    encoded = exam_capture_b64(attempt)
                    image = base64.b64decode(encoded, validate=True) if encoded else None
                except (ValueError, binascii.Error, OSError):
                    image = None
                image = export_image(image, "PNG") if image else None
                dni = dni or attempt.documento_declarado
                if image and dni and re.fullmatch(r"\d{8}", dni):
                    safe_dni = dni
                    name = (f"huella_examen/{safe_dni}x.png" if attempt.mano == "izquierda"
                            else f"huella_examen/{safe_dni}.png")
                    archive.writestr(name, image)
                else:
                    counts["capturas_examen_sin_imagen"] += 1

        audit.log_event(db, tenant_id=tenant_id, actor=actor["email"] or actor["name"],
                        endpoint=f"/v2/exam/{public_pid}/media-export", accion="exportar_imagenes_proceso",
                        alcance=str(public_pid), ip=request.client.host if request.client else None,
                        agente_usuario=request.headers.get("user-agent"),
                        request_id=getattr(request.state, "request_id", None), metadatos=counts)
        db.commit()
    except Exception:
        if path:
            Path(path).unlink(missing_ok=True)
        raise

    return FileResponse(path, media_type="application/zip", filename=f"fotos-huellas-proceso-{process.codigo}.zip",
                        headers={"Cache-Control": "no-store"}, background=BackgroundTask(os.unlink, path))


@router.get("/{pid}/media-export/dnis")
def media_export_documents(pid: int, actor=Depends(exam_admin), db: Session = Depends(get_db)):
    """Lista los DNI del proceso para que el escritorio descargue fotos con su clave RSA."""
    tid = actor["tenant_id"]
    pid = local_process_id(db, tid, pid)
    service.process(db, tid, pid)
    eligible = service.eligible_persons(db, tid, pid).subquery()
    documents = (db.query(Persona.documento)
                 .filter(Persona.inquilino_id == tid, Persona.id.in_(eligible))
                 .order_by(Persona.documento).all())
    return {"data": [row[0] for row in documents if re.fullmatch(r"\d{8}", row[0] or "")]}


class AdmissionStatusBody(BaseModel):
    nro_docs: list[str] = Field(min_length=1, max_length=100)


@router.get("/{pid}/inscripciones")
def admission_statuses(pid: int, actor=Depends(exam_user), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    pid = local_process_id(db, tid, pid)
    service.process(db, tid, pid)
    rows = db.query(AdmissionStatus).filter_by(inquilino_id=tid, proceso_id=pid).all()
    return {"data": [admission_row(row) for row in rows]}


def admission_row(row):
    return {"nro_doc": row.documento, "nombre": row.nombre, "estado": row.estado}


def query_admission_statuses(process, documents, actor):
    if not process.codigo.isascii() or not process.codigo.isdecimal() or int(process.codigo) <= 0:
        raise HTTPException(409, "El proceso no está vinculado a Admisión.")
    for dni in documents:
        valid_dni(dni)
    response = remote_json("/api/v1/inscripciones/consulta-inscritos", actor["remote_token"],
                           payload={"nro_docs": sorted(documents), "id_proceso": int(process.codigo)})
    if (not isinstance(response, dict) or response.get("status") is False
            or response.get("success") is False or not isinstance(response.get("data"), list)):
        raise HTTPException(502, "Admisión devolvió un formato de inscripciones desconocido.")
    results = {}
    for item in response["data"]:
        if (not isinstance(item, dict) or not isinstance(item.get("nro_doc"), str)
                or not isinstance(item.get("nombre"), str) or not isinstance(item.get("estado"), str)
                or not item["estado"].strip() or len(item["estado"].strip()) > 64 or len(item["nombre"]) > 512):
            raise HTTPException(502, "Admisión devolvió un registro de inscripción incompleto.")
        dni = item["nro_doc"].strip()
        if dni in documents:
            results[dni] = (item["nombre"], item["estado"].strip())
    return results


@router.get("/{pid}/inscripciones/{dni}")
def check_admission_status(pid: int, dni: str, actor=Depends(exam_user), db: Session = Depends(get_db)):
    process = service.process(db, actor["tenant_id"], local_process_id(db, actor["tenant_id"], pid))
    name, state = query_admission_statuses(process, {dni}, actor).get(dni, ("", ""))
    return {"nro_doc": dni, "nombre": name, "estado": state}


@router.post("/{pid}/inscripciones")
def refresh_admission_statuses(pid: int, body: AdmissionStatusBody, actor=Depends(exam_user),
                               db: Session = Depends(get_db)):
    if actor["role"] != 1:
        raise HTTPException(403, "Solo el administrador puede actualizar el padrón de inscritos.")
    tid = actor["tenant_id"]
    pid = local_process_id(db, tid, pid)
    process = service.process(db, tid, pid)
    documents = set(body.nro_docs)
    results = query_admission_statuses(process, documents, actor)

    db.query(Proceso.id).filter_by(id=pid, inquilino_id=tid).with_for_update().one()
    existing = {row.documento: row for row in db.query(AdmissionStatus)
                .filter_by(inquilino_id=tid, proceso_id=pid).filter(AdmissionStatus.documento.in_(documents))
                .with_for_update().all()}
    data = []
    for dni in sorted(documents):
        row = existing.get(dni)
        if row is None:
            row = AdmissionStatus(inquilino_id=tid, proceso_id=pid, documento=dni)
            db.add(row)
        row.nombre, row.estado = results.get(dni, ("", "NO INSCRITO"))
        data.append(admission_row(row))
    db.commit()
    return {"data": data}


def scalar_text(value):
    if isinstance(value, dict):
        return str(value.get("nombre") or value.get("name") or value.get("descripcion") or "")
    return str(value or "")


def study_program(data):
    program_keys = {"programa", "programaestudio", "programaestudios", "nombreprograma", "nombreprogramaestudios",
                    "escuelaprofesional", "nombreescuelaprofesional", "escuela", "nombreescuela", "carrera", "nombrecarrera"}
    wrappers = {"data", "postulante", "inscripcion", "postulacion", "detalleinscripcion", "datospostulante"}
    if not isinstance(data, dict):
        return ""
    for key, value in data.items():
        key = re.sub(r"[^a-z]", "", key.lower())
        if key in program_keys:
            text = value if isinstance(value, str) else ""
            if isinstance(value, dict):
                text = next((value[field] for field in ("nombre", "name", "descripcion", "denominacion")
                             if isinstance(value.get(field), str) and value[field].strip()), "")
            if text.strip() and not text.strip().isdecimal():
                return text.strip()[:250]
            nested = study_program(value)
            if nested:
                return nested
        if key in wrappers:
            nested = study_program(value)
            if nested:
                return nested
    return ""


def study_modality(data):
    modality_keys = {"modalidad", "nombremodalidad", "modalidadingreso", "tipoingreso",
                     "modalidadpostulacion", "modalidaddepostulacion"}
    wrappers = {"data", "postulante", "inscripcion", "postulacion", "detalleinscripcion", "datospostulante"}
    if not isinstance(data, dict):
        return ""
    for key, value in data.items():
        key = re.sub(r"[^a-z]", "", key.lower())
        if key in modality_keys:
            text = scalar_text(value).strip()
            if text:
                return text[:120]
        if key in wrappers:
            nested = study_modality(value)
            if nested:
                return nested
    return ""


def admission_profile(process_code, dni, actor):
    """Consulta expresamente el proceso, nunca una foto global de otro examen."""
    if not process_code.isdigit():
        return None
    response = remote_json(f"/api/get-postulante-pago/{dni}/{process_code}", actor["remote_token"])
    if not isinstance(response, dict) or ("status" in response and response["status"] is not True):
        return None
    data = response.get("data", response)
    if not isinstance(data, dict):
        return None
    declared = str(data.get("dni") or data.get("nro_doc") or data.get("documento") or dni)
    if declared != dni:
        return None
    names = scalar_text(data.get("nombres") or data.get("name"))
    surnames = scalar_text(data.get("apellidos")) or " ".join(filter(None, (
        scalar_text(data.get("primer_apellido")), scalar_text(data.get("segundo_apellido")))))
    program = study_program(data)
    photo = find_photo_value(data)
    return {"nombres": names, "apellidos": surnames, "programa": program,
            "modalidad": study_modality(data), "foto_url": photo}


def fetch_photo(url):
    if not isinstance(url, str):
        return None
    parsed = urllib.parse.urlparse(url)
    if parsed.scheme != "https" or parsed.hostname not in ("pixel.unap.edu.pe", "inscripciones.admision.unap.edu.pe"):
        return None
    try:
        # No seguir redirecciones hacia hosts no autorizados.
        class NoRedirect(urllib.request.HTTPRedirectHandler):
            def redirect_request(self, req, fp, code, msg, headers, newurl):
                return None
        with urllib.request.build_opener(NoRedirect).open(url, timeout=10) as r:
            image = r.read(3 * 1024 * 1024 + 1)
            if len(image) > 3 * 1024 * 1024 or not image.startswith((b"\xff\xd8\xff", b"\x89PNG")):
                return None
            return base64.b64encode(image).decode()
    except OSError:
        return None


@router.get("/template")
def template(actor=Depends(exam_admin)):
    # Un .xlsx mínimo y estándar, sin librerías de Office.
    out = io.BytesIO()
    with ZipFile(out, "w") as z:
        z.writestr("[Content_Types].xml", '<?xml version="1.0"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/></Types>')
        z.writestr("_rels/.rels", '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>')
        z.writestr("xl/workbook.xml", '<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Distribucion" sheetId="1" r:id="rId1"/></sheets></workbook>')
        z.writestr("xl/_rels/workbook.xml.rels", '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/></Relationships>')
        z.writestr("xl/worksheets/sheet1.xml", '<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><cols><col min="1" max="5" width="25" customWidth="1" style="0"/></cols><sheetData><row r="1">' + ''.join(f'<c r="{col}1" t="inlineStr"><is><t>{name}</t></is></c>' for col, name in zip("ABCDE", ("DNI", "Pabellón", "Aula", "Asiento", "Programa de estudios"))) + '</row></sheetData></worksheet>')
    return Response(out.getvalue(), media_type="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    headers={"Content-Disposition": 'attachment; filename="Distribucion-examen.xlsx"'})


@router.post("/{pid}/distribution/preview")
def preview(pid: int, archivo: UploadFile = File(...), actor=Depends(exam_admin), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    public_pid = pid
    pid = local_process_id(db, tid, pid)
    p = service.process(db, tid, pid)
    if not (archivo.filename or "").lower().endswith(".xlsx"):
        raise HTTPException(422, "Use un archivo Excel .xlsx.")
    rows = read_xlsx(archivo.file.read(10 * 1024 * 1024 + 1))
    # Normalizar antes de detectar duplicados (01234567 y 1234567 son el mismo DNI).
    for row in rows:
        dni = row.get("dni", "")
        if dni.isascii() and dni.isdigit() and len(dni) == 7:
            row["dni"] = dni.zfill(8)
    counts = {}
    for row in rows:
        counts[row.get("dni", "")] = counts.get(row.get("dni", ""), 0) + 1
    valid = []
    remote_unavailable = None
    for row in rows:
        errors = []
        dni = row.get("dni", "")
        if not re.fullmatch(r"[0-9]{8}", dni):
            errors.append("DNI debe tener ocho dígitos; use formato Texto en Excel.")
        if counts.get(row.get("dni", ""), 0) > 1:
            errors.append("DNI duplicado en el Excel.")
        for field in ("pabellon", "aula", "asiento"):
            if not row.get(field):
                errors.append(f"Falta {field}.")
        seat = row.get("asiento", "").strip()
        if seat and not re.fullmatch(r"[0-9]{1,20}", seat):
            errors.append("Asiento debe ser un número de hasta 20 dígitos.")
        elif seat:
            row["asiento"] = seat.zfill(2)
        if len(row.get("pabellon", "")) > 120 or len(row.get("aula", "")) > 120:
            errors.append("Texto demasiado largo.")
        person = db.query(Persona).filter_by(inquilino_id=tid, documento=dni).first() if not errors else None
        local_enrollment = person and service.enrolled(db, tid, pid, person.id)
        profile = None
        program = row.get("programa", "")
        if not errors and (not local_enrollment or not program):
            if remote_unavailable:
                if not local_enrollment:
                    errors.append(remote_unavailable)
            else:
                try:
                    profile = admission_profile(p.codigo, dni, actor)
                except HTTPException as exc:
                    remote_unavailable = exc.detail
                    if not local_enrollment:
                        errors.append(exc.detail)
        if not errors:
            expected = f"{person.nombres} {person.apellidos}" if local_enrollment else (
                f"{profile['nombres']} {profile['apellidos']}" if profile else "")
            if not local_enrollment and not profile:
                errors.append("DNI no inscrito en el proceso.")
            program = program or (profile or {}).get("programa", "")
            if not program:
                errors.append("Falta programa de estudios: complételo en el Excel.")
            if len(program) > 250:
                errors.append("Programa de estudios demasiado largo.")
            row["nombres"] = expected.strip()
            row["modalidad"] = row.get("modalidad", "") or (profile or {}).get("modalidad", "")
        row["programa"] = program
        row["error"] = " | ".join(errors)
        row["valido"] = not errors
        if not errors:
            valid.append(dict(row, persona_id=person.id if person else None, perfil=profile))
    token = str(uuid4())
    _get_redis().setex("exam:import:" + token, 900, json.dumps({"tenant": tid, "pid": public_pid,
        "actor": actor_name(actor), "rows": valid}))
    return {"preview_id": token, "validos": len(valid), "errores": len(rows) - len(valid), "filas": rows}


class CommitImport(BaseModel):
    preview_id: str


@router.post("/{pid}/distribution/commit")
def commit_distribution(pid: int, body: CommitImport, actor=Depends(exam_admin), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    public_pid = pid
    pid = local_process_id(db, tid, pid)
    service.process(db, tid, pid)
    from .models import Proceso
    db.query(Proceso).filter_by(id=pid, inquilino_id=tid).with_for_update().one()
    key = "exam:import:" + body.preview_id
    raw = _get_redis().get(key)
    if not raw:
        raise HTTPException(409, "La vista previa expiró. Cargue nuevamente el Excel.")
    saved = json.loads(raw)
    if (saved["tenant"], saved["pid"], saved["actor"]) != (tid, public_pid, actor_name(actor)):
        raise HTTPException(403, "Esta vista previa pertenece a otra sesión o proceso.")
    if not saved["rows"]:
        raise HTTPException(422, "No hay filas válidas para importar.")
    for row in saved["rows"]:
        person = db.query(Persona).filter_by(inquilino_id=tid, documento=row["dni"]).first()
        if person is None:
            profile = row["perfil"]
            if not profile:
                raise HTTPException(409, "Cambió la inscripción. Vuelva a validar el Excel.")
            person = Persona(inquilino_id=tid, documento=row["dni"], nombres=profile["nombres"], apellidos=profile["apellidos"])
            db.add(person)
            db.flush()
        ins = service.enrolled(db, tid, pid, person.id)
        if not ins:
            if not row["perfil"]:
                raise HTTPException(409, "Cambió la inscripción. Vuelva a validar el Excel.")
            db.add(Inscripcion(inquilino_id=tid, persona_id=person.id, proceso_id=pid, estado="pendiente"))
        item = service.assignment(db, tid, pid, person.id)
        if item is None:
            item = ExamAssignment(inquilino_id=tid, proceso_id=pid, persona_id=person.id)
            db.add(item)
        item.nombres = f"{person.nombres} {person.apellidos}".strip()
        item.pabellon, item.aula, item.asiento = row["pabellon"], row["aula"], row["asiento"]
        item.modalidad, item.programa = row.get("modalidad") or None, row["programa"]
        item.lote, item.cargado_por, item.fecha = body.preview_id, actor_name(actor), datetime.now(timezone.utc)
        # La foto se obtiene al consultar el DNI, evitando miles de descargas
        # durante la confirmación del Excel.
    db.commit()
    _get_redis().delete(key)
    return {"importados": len(saved["rows"]), "mensaje": "Distribución habilitada. Las filas con errores no se importaron."}


@router.get("/{pid}/candidate/{dni}")
def get_candidate(pid: int, dni: str, require_assignment: bool = True, include_fingerprints: bool = False, fingerprints_hand: str | None = None, actor=Depends(exam_user), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    pid = local_process_id(db, tid, pid)
    if not require_assignment and db.get(AdmissionStatus, (tid, pid, dni)) is None:
        # La bÃºsqueda manual aporta un DNI concreto. Consultar y cachear su estado
        # permite que una huella ya registrada en este proceso quede disponible
        # tambiÃ©n para la identificaciÃ³n biomÃ©trica posterior.
        try:
            process = service.process(db, tid, pid)
            name, state = query_admission_statuses(process, {dni}, actor).get(dni, ("", "NO INSCRITO"))
            db.add(AdmissionStatus(inquilino_id=tid, proceso_id=pid, documento=dni,
                                   nombre=name, estado=state))
            db.commit()
        except Exception:
            db.rollback()
    person = scoped_person(db, tid, pid, dni)
    result = service.candidate(db, tid, pid, person)
    if require_assignment and not result["asignado"]:
        raise HTTPException(409, "Postulante sin asignación habilitada para este proceso. Comuníquese con el responsable.")
    item = service.assignment(db, tid, pid, person.id)
    if not result["programa"] or not result["foto_b64"] or not result["modalidad"]:
        try:
            profile = admission_profile(result["codigo_proceso"], dni, actor) or {}
            if not result["programa"] and profile.get("programa"):
                result["programa"] = profile["programa"]
                status = db.get(AdmissionStatus, (tid, pid, dni))
                if status is not None and not status.programa:
                    status.programa = result["programa"]
            if profile.get("modalidad"):
                result["modalidad"] = profile["modalidad"]
                if item and not item.modalidad:
                    item.modalidad = profile["modalidad"]
            photo = fetch_photo(profile.get("foto_url")) if not result["foto_b64"] else None
            if photo:
                if item:
                    item.foto_b64 = photo
                result["foto_b64"], result["foto_disponible"] = photo, True
            if db.dirty:
                db.commit()
        except HTTPException:
            pass  # La ubicación validada sigue disponible; se informa si falta la foto.
    previous = service.pending_incident(db, tid, pid, person.id)
    result["alerta"] = "Incidente de identidad pendiente. Comuníquese con el responsable." if previous else ""
    result["asistencias"] = [service.attendance_dict(x) for x in db.query(ExamAttendance).filter_by(
        inquilino_id=tid, proceso_id=pid, persona_id=person.id).all()]
    if include_fingerprints:
        result["huellas_inscripcion"] = service.registration_fingerprints(db, tid, pid, person.id, fingerprints_hand)
    return result


class DoorBody(BaseModel):
    dni: str


@router.post("/{pid}/door")
def door(pid: int, body: DoorBody, actor=Depends(exam_user), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    pid = local_process_id(db, tid, pid)
    person = scoped_person(db, tid, pid, body.dni)
    db.query(Persona).filter_by(id=person.id, inquilino_id=tid).with_for_update().one()
    if not service.assignment(db, tid, pid, person.id):
        raise HTTPException(409, "Sin asignación válida en Excel. Comuníquese con el responsable.")
    if service.pending_incident(db, tid, pid, person.id):
        raise HTTPException(409, "Incidente de identidad pendiente. Comuníquese con el responsable antes de registrar asistencia.")
    result = service.add_attendance(db, tid, pid, person.id, "puerta", "revision_visual", actor_name(actor))
    db.commit()
    return result


class ManualAttendanceBody(DoorBody):
    captura_b64: str | None = Field(default=None, max_length=14 * 1024 * 1024)


class PendingManualAttendanceBody(ManualAttendanceBody):
    captura_b64: str = Field(min_length=1, max_length=14 * 1024 * 1024)
    captura_id: UUID
    capturada_en: datetime


@router.post("/{pid}/manual-attendance/sync")
def sync_manual_attendance(pid: int, body: PendingManualAttendanceBody,
                           actor=Depends(exam_user), db: Session = Depends(get_db)):
    if body.capturada_en.utcoffset() is None:
        raise HTTPException(422, "La fecha de captura debe incluir la zona horaria.")
    return manual_attendance(pid, body, actor, db)


@router.post("/{pid}/manual-attendance")
def manual_attendance(pid: int, body: ManualAttendanceBody, actor=Depends(exam_user), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    pid = local_process_id(db, tid, pid)
    person = scoped_person(db, tid, pid, body.dni)
    db.query(Persona).filter_by(id=person.id, inquilino_id=tid).with_for_update().one()
    control_id = str(body.captura_id) if isinstance(body, PendingManualAttendanceBody) else None
    if control_id:
        previous = db.query(ExamAttempt).filter_by(id=control_id).with_for_update().first()
        if previous:
            if (previous.inquilino_id, previous.proceso_id, previous.persona_id, previous.actor, previous.estado) != (
                    tid, pid, person.id, actor_name(actor), "asistencia_manual"):
                raise HTTPException(409, "El identificador de captura ya está en uso.")
            attendance = db.query(ExamAttendance).filter_by(
                inquilino_id=tid, proceso_id=pid, persona_id=person.id, canal="biometrica").with_for_update().one()
            return service.attendance_dict(attendance, True, attendance.control_id == control_id)
    if service.pending_incident(db, tid, pid, person.id):
        raise HTTPException(409, "Incidente de identidad pendiente. Comuníquese con el responsable.")
    capture = getattr(body, "captura_b64", None)
    if capture:
        try:
            raw = base64.b64decode(capture, validate=True)
        except ValueError:
            raise HTTPException(422, "La captura no es válida.")
        if len(raw) > 10 * 1024 * 1024 or not raw.startswith((b"\x89PNG\r\n\x1a\n", b"\xff\xd8\xff", b"BM")):
            raise HTTPException(422, "La captura debe ser una imagen PNG, JPEG o BMP válida.")
        control_id = control_id or str(uuid4())
        now = datetime.now(timezone.utc)
        captured_at = min(body.capturada_en, now) if isinstance(body, PendingManualAttendanceBody) else now
        db.add(ExamAttempt(id=control_id, inquilino_id=tid, proceso_id=pid, persona_id=person.id,
                           documento_declarado=body.dni, mano="derecha", dedo="no_declarado",
                           estado="asistencia_manual", captura_b64=save_exam_capture(raw, tid, person.id, control_id), evidencia="{}",
                           resultado={"estado": "asistencia_manual", "validacion": "revision_visual"},
                           motivo="Captura seleccionada por el operador en atención manual.",
                           actor=actor_name(actor), fecha=captured_at))
        db.flush()
    result = service.add_attendance(db, tid, pid, person.id, "biometrica", "validacion_manual", actor_name(actor), control_id)
    db.commit()
    return result


@router.post("/{pid}/biometric")
def biometric(pid: int, mano: str | None = Form(None), dedo: str | None = Form(None), dni: str | None = Form(None),
              huella: UploadFile = File(...), actor=Depends(exam_user), tenant=Depends(get_tenant), db: Session = Depends(get_db)):
    if dni:
        valid_dni(dni)
    pid = local_process_id(db, tenant.id, pid)
    image = huella.file.read(10 * 1024 * 1024 + 1)
    validate_file(tenant, image)
    return service.evaluate(db, tenant, pid, image, mano, dedo, actor_name(actor), dni)


class ManualBody(BaseModel):
    control_id: str
    motivo: str = Field(min_length=5, max_length=1000)
    incidente: bool


@router.post("/{pid}/manual")
def manual(pid: int, body: ManualBody, actor=Depends(exam_user), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    pid = local_process_id(db, tid, pid)
    if len(body.motivo.strip()) < 5:
        raise HTTPException(422, "Escriba un motivo de al menos cinco caracteres.")
    item = db.query(ExamAttempt).filter_by(id=body.control_id, inquilino_id=tid, proceso_id=pid).with_for_update().first()
    if item is None or item.actor != actor_name(actor):
        raise HTTPException(404, "Control no encontrado para este usuario.")
    if not item.documento_declarado or item.persona_id is None:
        raise HTTPException(409, "Ingrese el DNI y vuelva a evaluar la captura antes de confirmar.")
    person = scoped_person(db, tid, pid, item.documento_declarado)
    if person.id != item.persona_id:
        raise HTTPException(409, "La captura no corresponde al postulante inscrito.")
    if item.motivo:
        return {"estado": item.estado, "mensaje": "Este control ya fue confirmado; se conserva el registro original."}
    if item.estado == "verificado":
        raise HTTPException(409, "Este control ya registró asistencia verificada.")
    result = None
    if body.incidente:
        item.estado = "incidente_identidad"
    else:
        if item.estado != "validacion_manual_pendiente" or service.pending_incident(db, tid, pid, item.persona_id):
            raise HTTPException(409, "Hay discrepancias pendientes. Solo puede guardar un incidente, sin confirmar asistencia.")
        item.estado = "asistencia_manual"
        result = service.add_attendance(db, tid, pid, item.persona_id, "biometrica", "validacion_manual", actor_name(actor), item.id)
    item.motivo = body.motivo.strip()
    db.commit()
    return {"estado": item.estado, "asistencia": result, "mensaje": "Incidente guardado con evidencia; asistencia sin confirmar." if body.incidente else "Asistencia por validación manual registrada."}


def attendee_captures(db, tenant_id, dni, include_usb=False):
    valid_dni(dni)
    capture = ExamAttendance.control_id == ExamAttempt.id
    if include_usb:
        capture = or_(capture, ExamAttempt.estado == "verificada_usb")
    return (db.query(ExamAttempt)
            .join(ExamAttendance, capture
                  & (ExamAttendance.inquilino_id == ExamAttempt.inquilino_id)
                  & (ExamAttendance.proceso_id == ExamAttempt.proceso_id)
                  & (ExamAttendance.persona_id == ExamAttempt.persona_id))
            .join(Persona, Persona.id == ExamAttendance.persona_id)
            .filter(ExamAttempt.inquilino_id == tenant_id, Persona.inquilino_id == tenant_id,
                    Persona.documento == dni, ExamAttendance.canal == "biometrica"))


@router.get("/postulantes/{dni}/capturas")
def list_attendee_captures(dni: str, actor=Depends(exam_user), db: Session = Depends(get_db)):
    rows = (attendee_captures(db, actor["tenant_id"], dni, include_usb=actor.get("role") == 1)
            .join(Proceso, (Proceso.id == ExamAttempt.proceso_id)
                  & (Proceso.inquilino_id == ExamAttempt.inquilino_id))
            .with_entities(ExamAttendance.id, ExamAttempt.id.label("control_id"),
                           ExamAttempt.mano, ExamAttempt.dedo, ExamAttempt.actor.label("operador"),
                           Proceso.nombre.label("proceso_nombre"),
                           case((ExamAttempt.estado == "asistencia_manual", "validacion_manual"),
                                (ExamAttempt.estado == "verificada_usb", "verificada_usb"),
                                else_="verificada").label("condicion"), ExamAttempt.fecha)
            .order_by(ExamAttempt.fecha.desc(), ExamAttendance.id.desc()).all())
    return {"data": [dict(row._mapping) for row in rows]}


@router.get("/postulantes/{dni}/capturas/{control_id}")
def get_attendee_capture(dni: str, control_id: str, actor=Depends(exam_user), db: Session = Depends(get_db)):
    row = (attendee_captures(db, actor["tenant_id"], dni, include_usb=actor.get("role") == 1).filter(ExamAttempt.id == control_id)
           .first())
    capture = exam_capture_b64(row) if row else None
    if not capture:
        raise HTTPException(404, "Captura de examen no encontrada.")
    return {"captura_b64": capture}


@router.get("/{pid}/attendance-captures")
def attendance_captures(pid: int, actor=Depends(exam_user), db: Session = Depends(get_db),
                        after: int = Query(0, ge=0), limit: int = Query(250, ge=1, le=500)):
    tid = actor["tenant_id"]
    pid = local_process_id(db, tid, pid)
    service.process(db, tid, pid)
    rows = (db.query(ExamAttendance.id, ExamAttempt.id.label("control_id"), Persona.documento.label("dni"),
                     ExamAttempt.mano, ExamAttempt.dedo, ExamAttempt.fecha,
                     case((ExamAttempt.estado == "asistencia_manual", "validacion_manual"),
                          else_="verificada").label("condicion"))
            .select_from(ExamAttendance)
            .join(ExamAttempt, (ExamAttempt.id == ExamAttendance.control_id)
                  & (ExamAttempt.inquilino_id == ExamAttendance.inquilino_id)
                  & (ExamAttempt.proceso_id == ExamAttendance.proceso_id)
                  & (ExamAttempt.persona_id == ExamAttendance.persona_id))
            .join(Persona, (Persona.id == ExamAttendance.persona_id)
                  & (Persona.inquilino_id == ExamAttendance.inquilino_id))
            .filter(ExamAttendance.inquilino_id == tid, ExamAttendance.proceso_id == pid,
                    ExamAttendance.canal == "biometrica", ExamAttendance.id > after)
            .order_by(ExamAttendance.id).limit(limit + 1).all())
    page = rows[:limit]
    return {"data": [dict(row._mapping) for row in page],
            "next": page[-1].id if len(rows) > limit else None}


@router.get("/{pid}/controls/{control_id}/evidence")
def evidence(pid: int, control_id: str, actor=Depends(exam_user), db: Session = Depends(get_db)):
    pid = local_process_id(db, actor["tenant_id"], pid)
    row = db.query(ExamAttempt).filter_by(id=control_id, proceso_id=pid, inquilino_id=actor["tenant_id"]).first()
    if row is None:
        raise HTTPException(404, "Control no encontrado.")
    references = json.loads(row.evidencia)
    snapshot = json.loads(json.dumps(row.resultado))
    if snapshot.get("candidato"):
        snapshot["candidato"]["foto_b64"] = references.get("foto_inscripcion")
    return {"captura_b64": exam_capture_b64(row), "referencias": references, "resultado": snapshot}


@router.get("/{pid}/attendance-counts")
def attendance_counts(pid: int, actor=Depends(exam_user), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    pid = local_process_id(db, tid, pid)
    door_count, biometric_count, unique_count = db.query(
        func.count(distinct(case((ExamAttendance.canal == "puerta", ExamAttendance.persona_id)))),
        func.count(distinct(case((ExamAttendance.canal == "biometrica", ExamAttendance.persona_id)))),
        func.count(distinct(ExamAttendance.persona_id)),
    ).filter_by(inquilino_id=tid, proceso_id=pid, actor=actor_name(actor)).filter(
        ExamAttendance.canal.in_(("puerta", "biometrica"))).one()
    return {"puerta": door_count, "biometrica": biometric_count,
            "postulantes_unicos": unique_count}


@router.get("/{pid}/records")
def records(pid: int, actor=Depends(exam_user), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    pid = local_process_id(db, tid, pid)
    attendance = db.query(ExamAttendance, Persona).join(Persona, Persona.id == ExamAttendance.persona_id).filter(
        ExamAttendance.inquilino_id == tid, ExamAttendance.proceso_id == pid).order_by(ExamAttendance.fecha.desc()).limit(500).all()
    incidents = db.query(ExamAttempt).filter(ExamAttempt.inquilino_id == tid, ExamAttempt.proceso_id == pid,
        ExamAttempt.estado.in_(("discrepancia_historica", "historial_por_revisar", "discrepancia_identidad", "incidente_identidad",
                               "identidad_confirmada", "error_captura", "suplantacion_confirmada"))).order_by(ExamAttempt.fecha.desc()).limit(500).all()
    attendance_rows = []
    for record, person in attendance:
        assignment = service.assignment(db, tid, pid, person.id)
        attendance_rows.append(dict(service.attendance_dict(record), dni=person.documento,
            nombres=f"{person.nombres} {person.apellidos}".strip(),
            modalidad=(assignment.modalidad or "") if assignment else "",
            asiento=(assignment.asiento or "") if assignment else ""))
    return {"asistencias": attendance_rows,
            "incidentes": [{"control_id": x.id, "dni": x.documento_declarado or (db.get(Persona, x.persona_id).documento if x.persona_id else ""),
                            "estado": x.estado, "motivo": x.motivo, "actor": x.actor, "fecha": x.fecha.isoformat()} for x in incidents]}


class ResolveBody(BaseModel):
    control_id: str
    decision: str
    motivo: str = Field(min_length=5, max_length=1000)


@router.post("/{pid}/resolve")
def resolve(pid: int, body: ResolveBody, actor=Depends(exam_admin), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    pid = local_process_id(db, tid, pid)
    if body.decision not in ("identidad_confirmada", "error_captura", "suplantacion_confirmada") or len(body.motivo.strip()) < 5:
        raise HTTPException(422, "Seleccione una resolución válida y escriba el motivo.")
    item = db.query(ExamAttempt).filter_by(id=body.control_id, inquilino_id=tid, proceso_id=pid).first()
    if item is None or item.persona_id is None:
        raise HTTPException(409, "El incidente requiere una identidad declarada para su resolución.")
    db.query(Persona).filter_by(id=item.persona_id, inquilino_id=tid).with_for_update().one()
    rows = db.query(ExamAttempt).filter(ExamAttempt.inquilino_id == tid, ExamAttempt.proceso_id == pid,
        ExamAttempt.persona_id == item.persona_id, ExamAttempt.estado.in_(("discrepancia_historica", "historial_por_revisar",
            "discrepancia_identidad", "incidente_identidad", "suplantacion_confirmada"))).with_for_update().all()
    if not rows:
        raise HTTPException(409, "El incidente ya fue resuelto.")
    for row in rows:
        data = dict(row.resultado)
        resolutions = list(data.get("resoluciones", []))
        resolutions.append({"decision": body.decision, "motivo": body.motivo.strip(), "actor": actor_name(actor),
                            "fecha": datetime.now(timezone.utc).isoformat(), "estado_anterior": row.estado})
        data["resoluciones"] = resolutions
        row.resultado, row.estado = data, body.decision
    db.commit()
    return {"mensaje": f"Resolución guardada para {len(rows)} controles de este DNI. No se creó asistencia ni se modificaron las huellas de inscripción."}
