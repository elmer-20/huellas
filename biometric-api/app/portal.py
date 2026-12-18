"""Portal administrativo para consultar y editar postulantes."""

import base64
import binascii
import json
import re
import shutil
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta, timezone
from pathlib import Path
from tempfile import NamedTemporaryFile
from typing import Literal
from urllib.parse import urlsplit
from uuid import uuid4
from zipfile import ZIP_STORED, ZipFile

from fastapi import APIRouter, Depends, HTTPException, Query, Request, Response
from fastapi.responses import FileResponse, JSONResponse
from pydantic import BaseModel, Field
from redis.exceptions import RedisError
from sqlalchemy import func, or_, select, update
from sqlalchemy.orm import Session
from starlette.background import BackgroundTask

from .config import settings
from .db import get_db, SessionLocal
from .exam_api import AdmissionStatusBody, admission_profile, fetch_photo, refresh_admission_statuses
from .exam_auth import create_session, read_session, remote_json, session_key
from .exam_models import AdmissionStatus, ExamAttempt
from .exam_transfer_models import ExamLocalPhoto
from .models import Huella, Inquilino, Inscripcion, Persona, Proceso, RegistroVerificacion
from .security import _get_redis
from .services import audit, exam_day
from .services.capture_storage import exam_capture_b64
from .services.stages import capture_type

router = APIRouter(prefix="/portal", tags=["Portal administrativo"])
root = Path(__file__).resolve().parent
cookie = "biometric_portal"
private = {"Cache-Control": "no-store"}
_fingerprint_export_jobs: dict[str, dict] = {}
_fingerprint_export_lock = threading.Lock()


def process_people_with_evidence(db: Session, tenant_id: int, process_id: int, people):
    """Return process person IDs that still have a fingerprint or stored photo."""
    if not people:
        return set()
    person_ids = {person.id for person in people}
    evidence_ids = set(db.scalars(select(Huella.persona_id).where(
        Huella.inquilino_id == tenant_id, Huella.proceso_id == process_id,
        Huella.persona_id.in_(person_ids)).distinct()))
    storage = Path(settings.STORAGE_DIR) / str(tenant_id)
    for person in people:
        if person.id in evidence_ids:
            continue
        try:
            image_dir = storage / str(person.id)
            if image_dir.exists() and any(image_dir.iterdir()):
                evidence_ids.add(person.id)
        except OSError:
            pass
    return evidence_ids


def local_process_id(db: Session, tenant_id: int, external_id: int) -> int:
    process = db.scalar(select(Proceso).filter_by(inquilino_id=tenant_id, codigo=str(external_id)))
    if process is None:
        raise HTTPException(404, "Proceso no encontrado.")
    return process.id


login_rate_limit = """
local count = redis.call('INCR', KEYS[1])
if redis.call('TTL', KEYS[1]) < 0 then redis.call('EXPIRE', KEYS[1], 60) end
return count
"""


class Login(BaseModel):
    email: str = Field(min_length=3, max_length=254)
    password: str = Field(min_length=1, max_length=256)


class EditPerson(BaseModel):
    nombres: str = Field(min_length=1, max_length=200)
    apellidos: str = Field(min_length=1, max_length=200)


class ResolveNames(BaseModel):
    proceso: int
    personas: list[int] = Field(min_length=1, max_length=20)
    accion: Literal["nombres", "inscritos"] = "nombres"


class EditProcess(BaseModel):
    nombre: str = Field(min_length=1, max_length=200)
    estado: Literal["activo", "archivado"]


def tenant_id(db: Session) -> int:
    tenant = db.get(Inquilino, settings.PORTAL_TENANT_ID) if settings.PORTAL_TENANT_ID else None
    if not tenant or not tenant.activo:
        raise HTTPException(503, "El portal no está configurado para esta institución.")
    return tenant.id


def portal_user(request: Request, db: Session = Depends(get_db)):
    token = request.cookies.get(cookie)
    if not token:
        raise HTTPException(401, "Inicia sesión.")
    actor = read_session(token, tenant_id(db))
    if actor["role"] != 1:
        raise HTTPException(403, "Se requiere una cuenta administradora de Admisión.")
    return actor


def portal_action(request: Request):
    if request.headers.get("X-Portal-Action") != "1":
        raise HTTPException(403, "Solicitud del portal no válida.")


def _build_fingerprint_export(job_id: str, external_process_id: int, actor: dict, request_info: dict):
    db = SessionLocal()
    temporary_path = None
    try:
        tid = actor["tenant_id"]
        process_id = local_process_id(db, tid, external_process_id)
        process = db.get(Proceso, process_id)
        if process is None:
            raise HTTPException(404, "Proceso no encontrado.")
        folder = f"huellas_{process.codigo}"
        enrolled = (db.query(Persona.id, Persona.documento)
                    .join(Inscripcion, (Inscripcion.persona_id == Persona.id)
                          & (Inscripcion.inquilino_id == Persona.inquilino_id)
                          & (Inscripcion.proceso_id == process_id))
                    .filter(Persona.inquilino_id == tid, Inscripcion.inquilino_id == tid))
        total = enrolled.count()
        with NamedTemporaryFile(suffix=".zip", delete=False) as temporary:
            temporary_path = temporary.name

        files = errors = processed = 0
        with ZipFile(temporary_path, "w", compression=ZIP_STORED) as archive:
            archive.writestr(folder + "/", b"")
            for offset in range(0, total, 200):
                people = (enrolled.order_by(Persona.documento, Persona.id)
                          .offset(offset).limit(200).all())
                person_ids = [person_id for person_id, _ in people]
                image_by_person = {person_id: {} for person_id in person_ids}
                chosen_hands = {person_id: set() for person_id in person_ids}
                prints = (db.query(Huella)
                          .filter(Huella.inquilino_id == tid, Huella.proceso_id == process_id,
                                  Huella.persona_id.in_(person_ids), Huella.mano.in_(exam_day.HANDS))
                          .order_by(Huella.persona_id, Huella.mano,
                                    Huella.fecha_creacion.desc(), Huella.id.desc()).all()) if person_ids else []
                for fingerprint in prints:
                    person_id, hand = fingerprint.persona_id, fingerprint.mano
                    if hand in chosen_hands[person_id] or capture_type(fingerprint.etapa) != "inscripcion":
                        continue
                    chosen_hands[person_id].add(hand)
                    try:
                        encoded = exam_day.image_b64(fingerprint)
                        image = base64.b64decode(encoded, validate=True) if encoded else None
                    except (ValueError, TypeError, binascii.Error, OSError):
                        image = None
                    if image:
                        image_by_person[person_id][hand] = image
                    else:
                        errors += 1

                for person_id, dni in people:
                    if not re.fullmatch(r"[0-9]{8}", dni or ""):
                        continue
                    for hand, suffix in (("derecha", ""), ("izquierda", "x")):
                        image = image_by_person[person_id].get(hand)
                        if image:
                            archive.writestr(f"{folder}/{dni}{suffix}.png", image)
                            files += 1
                processed = min(offset + len(people), total)
                with _fingerprint_export_lock:
                    _fingerprint_export_jobs[job_id].update(processed=processed, total=total,
                                                            files=files, errors=errors)

        audit.log_event(db, tenant_id=tid, actor=actor["email"] or actor["name"],
                        endpoint=f"/portal/api/procesos/{external_process_id}/huellas-export",
                        accion="exportar_huellas_inscripcion_zip", alcance=str(external_process_id),
                        ip=request_info.get("ip"), agente_usuario=request_info.get("user_agent"),
                        request_id=request_info.get("request_id"),
                        metadatos={"postulantes": processed, "archivos": files, "errores": errors})
        db.commit()
        with _fingerprint_export_lock:
            _fingerprint_export_jobs[job_id].update(status="ready", path=temporary_path,
                                                     filename=f"{folder}.zip")
    except Exception as exc:
        if temporary_path:
            Path(temporary_path).unlink(missing_ok=True)
        with _fingerprint_export_lock:
            job = _fingerprint_export_jobs.get(job_id)
            if job:
                job.update(status="error", error=str(exc)[:500])
    finally:
        db.close()


def _fingerprint_export_job(job_id: str, actor: dict):
    with _fingerprint_export_lock:
        job = _fingerprint_export_jobs.get(job_id)
        if not job or (job["status"] != "processing" and time.time() - job["created"] > 6 * 3600):
            if job:
                if job.get("path"):
                    Path(job["path"]).unlink(missing_ok=True)
                _fingerprint_export_jobs.pop(job_id, None)
            raise HTTPException(404, "La exportación venció. Inicie una nueva descarga.")
        if job["tenant_id"] != actor["tenant_id"]:
            raise HTTPException(404, "No se encontró la exportación.")
        return dict(job)


def _cleanup_fingerprint_export(job_id: str, path: str):
    Path(path).unlink(missing_ok=True)
    with _fingerprint_export_lock:
        _fingerprint_export_jobs.pop(job_id, None)


@router.get("/", include_in_schema=False)
def home():
    return FileResponse(root / "portal_ui/index.html", headers={
        **private, "Content-Security-Policy": "default-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'",
        "Referrer-Policy": "no-referrer",
    })


@router.get("/assets/{asset}", include_in_schema=False)
def assets(asset: str):
    if asset not in ("portal.css", "portal.js", "logo-una-puno.png"):
        raise HTTPException(404)
    return FileResponse(root / "portal_ui" / asset)


@router.post("/api/session", dependencies=[Depends(portal_action)])
def login(body: Login, request: Request, db: Session = Depends(get_db)):
    tid = tenant_id(db)
    throttle = f"portal:login:{request.client.host if request.client else 'unknown'}"
    try:
        count = _get_redis().eval(login_rate_limit, 1, throttle)
    except RedisError as exc:
        raise HTTPException(503, "El servicio de sesiones no está disponible.") from exc
    if count > 10:
        raise HTTPException(429, "Espera un minuto e inténtalo de nuevo.")
    upstream = remote_json("/api/login", form={"email": body.email.strip(), "password": body.password})
    if not isinstance(upstream, dict) or upstream.get("status") is not True:
        raise HTTPException(401, "Admisión no pudo iniciar sesión con esas credenciales.")
    profile = upstream.get("data") if isinstance(upstream, dict) else None
    if not isinstance(profile, dict) or str(profile.get("id_rol")) != "1":
        raise HTTPException(403, "Se requiere una cuenta administradora de Admisión.")
    try:
        token = create_session(tid, upstream)
    except RedisError as exc:
        raise HTTPException(503, "El servicio de sesiones no está disponible.") from exc
    response = JSONResponse({"nombre": profile.get("name") or body.email}, headers=private)
    response.set_cookie(cookie, token, max_age=43200, secure=settings.PORTAL_SECURE_COOKIE,
                        httponly=True, samesite="strict", path=request.scope.get("root_path", "") + "/portal")
    return response


@router.delete("/api/session", dependencies=[Depends(portal_action)])
def logout(request: Request):
    token = request.cookies.get(cookie)
    if token:
        _get_redis().delete(session_key(token))
    response = Response(status_code=204, headers=private)
    response.delete_cookie(cookie, path=request.scope.get("root_path", "") + "/portal", secure=settings.PORTAL_SECURE_COOKIE,
                           httponly=True, samesite="strict")
    return response


@router.get("/api/session")
def session(actor=Depends(portal_user)):
    return JSONResponse({"nombre": actor["name"] or actor["email"]}, headers=private)


@router.get("/api/procesos")
def processes(actor=Depends(portal_user), db: Session = Depends(get_db)):
    rows = db.scalars(select(Proceso).where(Proceso.inquilino_id == actor["tenant_id"])).all()
    rows.sort(key=lambda p: (int(p.codigo) if p.codigo.isascii() and p.codigo.isdecimal() else -1, p.id),
              reverse=True)
    return JSONResponse([{"id": int(p.codigo), "codigo": p.codigo, "nombre": p.nombre, "estado": p.estado} for p in rows],
                        headers=private)


@router.post("/api/procesos/{process_id}/huellas-export/jobs", dependencies=[Depends(portal_action)])
def start_fingerprint_export(process_id: int, request: Request, actor=Depends(portal_user),
                             db: Session = Depends(get_db)):
    process_local_id = local_process_id(db, actor["tenant_id"], process_id)
    process = db.get(Proceso, process_local_id)
    if process is None:
        raise HTTPException(404, "Proceso no encontrado.")
    job_id = str(uuid4())
    with _fingerprint_export_lock:
        if any(job["tenant_id"] == actor["tenant_id"] and job["process_id"] == process_id
               and job["status"] == "processing" for job in _fingerprint_export_jobs.values()):
            raise HTTPException(409, "Ya se está preparando un ZIP de huellas para este proceso.")
        _fingerprint_export_jobs[job_id] = {
            "tenant_id": actor["tenant_id"], "process_id": process_id, "status": "processing",
            "created": time.time(), "processed": 0, "total": 0, "files": 0, "errors": 0,
        }
    request_info = {"ip": request.client.host if request.client else None,
                    "user_agent": request.headers.get("user-agent"),
                    "request_id": getattr(request.state, "request_id", None)}
    threading.Thread(target=_build_fingerprint_export,
                     args=(job_id, process_id, actor, request_info), daemon=True).start()
    return JSONResponse({"job_id": job_id, "status": "processing"}, status_code=202, headers=private)


@router.get("/api/huellas-export/jobs/{job_id}")
def fingerprint_export_status(job_id: str, actor=Depends(portal_user)):
    job = _fingerprint_export_job(job_id, actor)
    return JSONResponse({key: job.get(key) for key in
                         ("status", "processed", "total", "files", "errors", "error")}, headers=private)


@router.get("/api/huellas-export/jobs/{job_id}/download")
def download_fingerprint_export(job_id: str, actor=Depends(portal_user)):
    job = _fingerprint_export_job(job_id, actor)
    if job["status"] != "ready" or not Path(job["path"]).is_file():
        raise HTTPException(409, "El ZIP todavía no está listo.")
    return FileResponse(job["path"], media_type="application/zip", filename=job["filename"],
                        headers=private,
                        background=BackgroundTask(_cleanup_fingerprint_export, job_id, job["path"]))


@router.put("/api/procesos/{process_id}", dependencies=[Depends(portal_action)])
def edit_process(process_id: int, body: EditProcess, actor=Depends(portal_user), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    process = db.scalar(select(Proceso).filter_by(codigo=str(process_id), inquilino_id=tid))
    if process is None:
        raise HTTPException(404, "Proceso no encontrado.")
    name = body.nombre.strip()
    if not name:
        raise HTTPException(422, "Escribe el nombre del proceso.")
    process.nombre, process.estado = name, body.estado
    audit.log_event(db, tenant_id=tid, actor=actor["email"] or actor["name"], endpoint="/portal/api/procesos",
                    accion="actualizar_proceso", alcance=str(process.id))
    db.commit()
    return JSONResponse({"id": int(process.codigo), "codigo": process.codigo, "nombre": name, "estado": body.estado},
                        headers=private)


@router.get("/api/panel")
def overview(proceso: int | None = None, actor=Depends(portal_user), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    proceso_local = local_process_id(db, tid, proceso) if proceso is not None else None
    people_count = select(func.count(Persona.id)).where(Persona.inquilino_id == tid)
    admissions = select(func.count(func.distinct(AdmissionStatus.documento))).where(
        AdmissionStatus.inquilino_id == tid, func.upper(AdmissionStatus.estado) == "INSCRITO")
    fingerprints = select(Huella).where(Huella.inquilino_id == tid)
    if proceso is not None:
        candidates = db.scalars(select(Persona).join(Inscripcion).where(
            Persona.inquilino_id == tid, Inscripcion.inquilino_id == tid,
            Inscripcion.proceso_id == proceso_local)).all()
        eligible_ids = process_people_with_evidence(db, tid, proceso_local, candidates)
        people_count = len(eligible_ids)
        admissions = admissions.where(AdmissionStatus.proceso_id == proceso_local)
        fingerprints = fingerprints.where(Huella.proceso_id == proceso_local)
    total = db.scalar(select(func.count()).select_from(fingerprints.subquery()))
    observed = db.scalar(select(func.count()).select_from(
        fingerprints.where(Huella.estado_consistencia == "observado").subquery()))
    today = datetime.now(timezone.utc).date()
    start = today - timedelta(days=6)
    day = func.date(Huella.fecha_creacion)
    daily = fingerprints.with_only_columns(day, func.count()).where(
        Huella.fecha_creacion >= datetime.combine(start, datetime.min.time(), tzinfo=timezone.utc)).group_by(day)
    counts = {str(date): count for date, count in db.execute(daily)}
    days = [(start + timedelta(days=offset)).isoformat() for offset in range(7)]
    return JSONResponse({"postulantes": people_count if proceso is not None else db.scalar(people_count), "inscritos": db.scalar(admissions),
                         "huellas": total, "observadas": observed,
                         "actividad": [{"dia": date, "total": counts.get(date, 0)} for date in days]}, headers=private)


@router.get("/api/auditoria")
def administrative_audit(pagina: int = Query(1, ge=1, le=10000), actor=Depends(portal_user),
                         db: Session = Depends(get_db)):
    query = select(RegistroVerificacion).filter_by(inquilino_id=actor["tenant_id"]).where(
        RegistroVerificacion.accion.in_(("actualizar_persona", "actualizar_proceso")))
    rows = db.scalars(query.order_by(RegistroVerificacion.fecha.desc(), RegistroVerificacion.id.desc())
                      .offset((pagina - 1) * 20).limit(21)).all()
    return JSONResponse({"siguiente": len(rows) > 20, "filas": [
        {"fecha": r.fecha.isoformat(), "actor": r.actor, "accion": r.accion} for r in rows[:20]
    ]}, headers=private)


@router.get("/api/postulantes")
def people(q: str = Query("", max_length=100), proceso: int | None = None,
           pagina: int = Query(1, ge=1, le=10000), actor=Depends(portal_user), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    proceso_local = local_process_id(db, tid, proceso) if proceso is not None else None
    query = select(Persona).where(Persona.inquilino_id == tid)
    if proceso is not None:
        query = query.join(Inscripcion).where(Inscripcion.proceso_id == proceso_local, Inscripcion.inquilino_id == tid)
    if q.strip():
        term = q.strip()
        query = query.where(or_(Persona.documento.contains(term, autoescape=True),
                                Persona.nombres.contains(term, autoescape=True),
                                Persona.apellidos.contains(term, autoescape=True)))
    if proceso is not None:
        candidates = db.scalars(query.order_by(Persona.documento, Persona.id)).all()
        eligible_ids = process_people_with_evidence(db, tid, proceso_local, candidates)
        candidates = [person for person in candidates if person.id in eligible_ids]
        total = len(candidates)
        rows = candidates[(pagina - 1) * 20:pagina * 20 + 1]
    else:
        rows = db.scalars(query.order_by(Persona.documento, Persona.id)
                          .offset((pagina - 1) * 20).limit(21)).all()
        total = db.scalar(select(func.count()).select_from(query.subquery()))
    page_rows = rows[:20]
    admissions = {}
    if proceso is not None and page_rows:
        admissions = {r.documento: r for r in db.scalars(select(AdmissionStatus).where(
            AdmissionStatus.inquilino_id == tid, AdmissionStatus.proceso_id == proceso_local,
            AdmissionStatus.documento.in_([p.documento for p in page_rows])))}
    return JSONResponse({"total": total, "siguiente": len(rows) > 20, "filas": [
        {"id": p.id, "dni": p.documento, "nombres": p.nombres, "apellidos": p.apellidos,
         "nombre_mostrado": f"{p.nombres} {p.apellidos}".strip(),
         "nombre_inscripcion": admissions[p.documento].nombre if p.documento in admissions else "",
         "estado_inscripcion": (admissions[p.documento].estado or "Sin confirmación")
         if p.documento in admissions else "Sin consultar"} for p in page_rows
    ]}, headers=private)


@router.post("/api/postulantes/actualizar-nombres", dependencies=[Depends(portal_action)])
def resolve_names(body: ResolveNames, actor=Depends(portal_user), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    process = db.scalar(select(Proceso).filter_by(inquilino_id=tid, codigo=str(body.proceso)))
    if not process or not process.codigo.isascii() or not process.codigo.isdecimal():
        raise HTTPException(404, "La convocatoria no está vinculada a Admisión.")
    registrations = select(Persona.id, Persona.documento).join(Inscripcion).where(
        Persona.inquilino_id == tid, Inscripcion.inquilino_id == tid, Inscripcion.proceso_id == process.id,
        Persona.id.in_(body.personas))
    if body.accion == "inscritos":
        # Reconsultar también los ya confirmados: Admision puede haberlos retirado
        # desde la última sincronización y esa ausencia debe limpiar el estado guardado.
        rows = db.execute(registrations).all()
        documents = [dni for _, dni in rows if len(dni) == 8 and dni.isascii() and dni.isdecimal()]
        if not documents:
            return JSONResponse({"consultados": 0, "confirmados": 0}, headers=private)
        result = refresh_admission_statuses(body.proceso, AdmissionStatusBody(nro_docs=documents), actor, db)
        confirmed_count = sum(row["estado"].upper() == "INSCRITO" for row in result["data"])
        return JSONResponse({"consultados": len(documents), "confirmados": confirmed_count}, headers=private)
    code = process.codigo
    process_name = " ".join(process.nombre.casefold().split())
    missing = or_(func.trim(Persona.nombres) == "", func.trim(Persona.apellidos) == "")
    rows = db.execute(registrations.where(missing)).all()
    db.rollback()

    def lookup_name(row):
        person_id, dni = row
        try:
            profile = admission_profile(code, dni, actor)
        except HTTPException as exc:
            if exc.status_code == 404:
                return None
            raise
        if not profile:
            return None
        names = profile["nombres"].strip()
        surnames = profile["apellidos"].strip()
        if not names or not surnames or len(names) > 200 or len(surnames) > 200:
            return None
        if " ".join(f"{names} {surnames}".casefold().split()) == process_name:
            return None
        return person_id, names, surnames

    with ThreadPoolExecutor(max_workers=4) as pool:
        resolved = list(filter(None, pool.map(lookup_name, rows)))
    for person_id, names, surnames in resolved:
        db.execute(update(Persona).where(Persona.id == person_id, Persona.inquilino_id == tid, missing).values(
            nombres=func.coalesce(func.nullif(func.trim(Persona.nombres), ""), names),
            apellidos=func.coalesce(func.nullif(func.trim(Persona.apellidos), ""), surnames)))
    db.commit()
    return JSONResponse({"actualizados": len(resolved)}, headers=private)


def find_person(db, tid, person_id):
    person = db.scalar(select(Persona).filter_by(id=person_id, inquilino_id=tid))
    if person is None:
        raise HTTPException(404, "Postulante no encontrado.")
    return person


@router.get("/api/postulantes/{person_id}")
def detail(person_id: int, actor=Depends(portal_user), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    person = find_person(db, tid, person_id)
    enrollments = db.execute(select(Proceso, Inscripcion).join(Inscripcion).where(
        Proceso.inquilino_id == tid, Inscripcion.inquilino_id == tid, Inscripcion.persona_id == person_id
    ).order_by(Proceso.id.desc()))
    processes = [{"id": int(p.codigo), "codigo": p.codigo, "nombre": p.nombre, "estado": i.estado} for p, i in enrollments]
    prints = db.scalars(select(Huella).filter_by(inquilino_id=tid, persona_id=person_id)
                        .order_by(Huella.fecha_creacion.desc(), Huella.id.desc()))
    images = [{"url": f"api/huellas/{h.id}", "proceso": int(db.get(Proceso, h.proceso_id).codigo) if h.proceso_id else None,
               "tipo": capture_type(h.etapa) or h.etapa, "mano": h.mano, "dedo": h.dedo,
               "estado": h.estado_consistencia, "fecha": h.fecha_creacion.isoformat()} for h in prints]
    attempts = db.scalars(select(ExamAttempt).filter_by(inquilino_id=tid, persona_id=person_id).where(
        ExamAttempt.estado.in_(("verificado", "verificada_usb")),
        ExamAttempt.dedo.in_(exam_day.FINGERS)).order_by(ExamAttempt.fecha.desc()))
    images += [{"url": f"api/capturas/{h.id}", "proceso": int(db.get(Proceso, h.proceso_id).codigo) if h.proceso_id else None, "tipo": "examen",
                "mano": h.mano, "dedo": h.dedo, "estado": h.estado, "fecha": h.fecha.isoformat()} for h in attempts]
    images.sort(key=lambda h: h["fecha"], reverse=True)
    return JSONResponse({"id": person.id, "dni": person.documento, "nombres": person.nombres,
                         "apellidos": person.apellidos, "nombre_mostrado": f"{person.nombres} {person.apellidos}".strip(),
                         "procesos": processes, "huellas": images}, headers=private)


@router.put("/api/postulantes/{person_id}", dependencies=[Depends(portal_action)])
def edit(person_id: int, body: EditPerson, actor=Depends(portal_user), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    person = find_person(db, tid, person_id)
    names, surnames = body.nombres.strip(), body.apellidos.strip()
    if not names or not surnames:
        raise HTTPException(422, "Completa los nombres y apellidos.")
    person.nombres, person.apellidos = names, surnames
    audit.log_event(db, tenant_id=tid, actor=actor["email"] or actor["name"], endpoint="/portal/api/postulantes",
                    accion="actualizar_persona", persona_id=person.id)
    db.commit()
    return JSONResponse({"nombres": names, "apellidos": surnames}, headers=private)


def image_response(encoded):
    try:
        data = base64.b64decode(encoded or "", validate=True)
    except (ValueError, binascii.Error):
        data = b""
    for signature, content_type in ((b"\xff\xd8", "image/jpeg"), (b"\x89PNG", "image/png"), (b"BM", "image/bmp")):
        if data.startswith(signature):
            return Response(data, media_type=content_type, headers={**private, "X-Content-Type-Options": "nosniff"})
    if data.startswith(b"RIFF") and data[8:12] == b"WEBP":
        return Response(data, media_type="image/webp", headers={**private, "X-Content-Type-Options": "nosniff"})
    raise HTTPException(404, "Imagen no disponible.")


@router.get("/api/huellas/{capture_id}")
def fingerprint(capture_id: int, actor=Depends(portal_user), db: Session = Depends(get_db)):
    row = db.scalar(select(Huella).filter_by(id=capture_id, inquilino_id=actor["tenant_id"]))
    return image_response(exam_day.image_b64(row) if row else None)


@router.get("/api/capturas/{capture_id}")
def exam_image(capture_id: str, actor=Depends(portal_user), db: Session = Depends(get_db)):
    row = db.scalar(select(ExamAttempt).filter_by(id=capture_id, inquilino_id=actor["tenant_id"]).where(
        ExamAttempt.persona_id.is_not(None), ExamAttempt.estado.in_(("verificado", "verificada_usb")),
        ExamAttempt.dedo.in_(exam_day.FINGERS)))
    return image_response(exam_capture_b64(row) if row else None)


@router.get("/api/postulantes/{person_id}/foto/{process_id}")
def photo(person_id: int, process_id: int, actor=Depends(portal_user), db: Session = Depends(get_db)):
    tid = actor["tenant_id"]
    person = find_person(db, tid, person_id)
    process = db.scalar(select(Proceso).filter_by(codigo=str(process_id), inquilino_id=tid))
    if not process or not exam_day.enrolled(db, tid, process.id, person_id):
        raise HTTPException(404, "Foto no disponible.")
    assignment = exam_day.assignment(db, tid, process.id, person_id)
    cached = db.get(ExamLocalPhoto, (tid, process.id, person.documento))
    encoded = (assignment.foto_b64 if assignment else None) or (cached.foto_b64 if cached else None)
    if not encoded:
        profile = admission_profile(process.codigo, person.documento, actor)
        encoded = fetch_photo(profile.get("foto_url")) if profile else None
    return image_response(encoded)


@router.get("/descargas/windows")
def download(request: Request, actor=Depends(portal_user)):
    path = root.parent / "distribucion/AdmisionBiometrica-win-x86.zip"
    if not path.is_file():
        raise HTTPException(404, "El paquete de Windows aún no está disponible en este servidor.")
    address = settings.DESKTOP_API_URL.strip().rstrip("/")
    if not address and request.url.hostname in ("localhost", "127.0.0.1"):
        address = "http://127.0.0.1:8080"
    parsed = urlsplit(address)
    local = parsed.hostname in ("localhost", "127.0.0.1")
    if (not parsed.hostname or parsed.username or parsed.password or parsed.query or parsed.fragment
            or (parsed.scheme != "https" and not (local and parsed.scheme == "http"))):
        raise HTTPException(503, "La dirección de la aplicación de escritorio no está configurada.")
    with NamedTemporaryFile(suffix=".zip", delete=False) as temp:
        configured = Path(temp.name)
    try:
        shutil.copyfile(path, configured)
        with ZipFile(configured, "a") as package:
            package.writestr("conexion.json", json.dumps({"api_url": address}))
    except Exception:
        configured.unlink(missing_ok=True)
        raise
    return FileResponse(configured, filename=path.name, media_type="application/zip", headers=private,
                        background=BackgroundTask(configured.unlink, missing_ok=True))
