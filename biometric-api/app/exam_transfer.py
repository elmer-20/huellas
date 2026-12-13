"""Preparación del examen e importación de asistencias por USB."""
import base64
import binascii
import hmac
import json
import os
import re
import shutil
import sqlite3
from contextlib import closing
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
from pathlib import Path
from tempfile import NamedTemporaryFile, TemporaryDirectory
from typing import Annotated
from uuid import UUID, uuid4, uuid5
from zipfile import BadZipFile, ZipFile

from cryptography.exceptions import InvalidTag
from fastapi import APIRouter, Depends, File, Form, HTTPException, Request, UploadFile
from fastapi.responses import FileResponse
from pydantic import BaseModel, Field, ValidationError
from typing import Literal
from starlette.background import BackgroundTask

from .config import get_tenant_config
from .db import get_db
from .exam_api import admission_profile, fetch_photo, scoped_person
from .exam_auth import exam_admin
from .services.capture_storage import save_exam_capture
from .exam_models import AdmissionStatus, ExamAssignment, ExamAttempt
from .exam_transfer_models import ExamLocalPhoto, ExamPackage, LocalExamOperator
from .models import Huella, Inquilino, Persona, Proceso
from .security import validate_file
from .services import exam_day, exam_packages
from .services.process_ids import external_process_id, local_process_id
from .services.exam_import import same_name

admin_router = APIRouter(prefix="/v2/exam-transfer", tags=["Preparación de examen"])


def username(value):
    value = value.strip().lower()
    if not re.fullmatch(r"[a-z0-9][a-z0-9_.-]{1,63}", value):
        raise HTTPException(422, "Use entre 2 y 64 caracteres para el usuario local.")
    return value


def credential(password):
    salt = os.urandom(16)
    return salt.hex() + ":" + exam_packages.password_key(password, salt).hex()


def authenticate(operator, password):
    if operator is None or not operator.activo:
        raise HTTPException(401, "Usuario o clave local no válidos para el proceso.")
    salt, expected = operator.clave.split(":")
    if not hmac.compare_digest(exam_packages.password_key(password, bytes.fromhex(salt)).hex(), expected):
        raise HTTPException(401, "Usuario o clave local no válidos para el proceso.")


class OperatorBody(BaseModel):
    nombre: str = Field(min_length=1, max_length=160)
    password: str | None = Field(default=None, min_length=5, max_length=128)
    rol: Literal["operador", "administrador"] = "operador"
    activo: bool = True


@admin_router.get("/{pid}/operadores")
def list_operators(pid: int, actor=Depends(exam_admin), db=Depends(get_db)):
    tid = actor["tenant_id"]
    pid = local_process_id(db, tid, pid)
    process = exam_day.process(db, tid, pid)
    rows = db.query(LocalExamOperator).filter_by(inquilino_id=tid, proceso_id=pid).order_by(LocalExamOperator.usuario)
    return {"id": external_process_id(process), "codigo": process.codigo, "data": [
        {"usuario": row.usuario, "nombre": row.nombre, "rol": row.rol, "activo": row.activo} for row in rows]}


@admin_router.put("/{pid}/operadores/{user}")
def save_operator(pid: int, user: str, body: OperatorBody, actor=Depends(exam_admin), db=Depends(get_db)):
    tid = actor["tenant_id"]
    pid = local_process_id(db, tid, pid)
    exam_day.process(db, tid, pid)
    user = username(user)
    operator = db.get(LocalExamOperator, (tid, pid, user))
    if operator is None:
        if body.password is None:
            raise HTTPException(422, "Defina una clave para el nuevo operador.")
        operator = LocalExamOperator(inquilino_id=tid, proceso_id=pid, usuario=user)
        db.add(operator)
    operator.nombre, operator.activo = body.nombre.strip(), body.activo
    operator.rol = body.rol
    if body.password is not None:
        operator.clave = credential(body.password)
    db.commit()
    return {"usuario": user}


def roster_candidates(db, tenant_id, process, actor):
    pid = process.id
    code = process.codigo
    eligible = exam_day.eligible_persons(db, tenant_id, pid)
    last_id = 0
    with ThreadPoolExecutor(max_workers=4) as pool:
        while True:
            rows = (db.query(Persona, ExamAssignment).outerjoin(ExamAssignment,
                    (ExamAssignment.inquilino_id == tenant_id) & (ExamAssignment.proceso_id == pid)
                    & (ExamAssignment.persona_id == Persona.id))
                    .filter(Persona.id.in_(eligible.statement), Persona.id > last_id)
                    .order_by(Persona.id).limit(32).all())
            if not rows:
                break
            last_id = rows[-1][0].id
            prints = {}
            print_query = db.query(Huella).filter(Huella.inquilino_id == tenant_id,
                    Huella.persona_id.in_([person.id for person, _ in rows]),
                    ~Huella.estado_consistencia.in_(exam_day.BAD_STATES))
            for h in print_query:
                prints.setdefault(h.persona_id, []).append({
                    "id": h.id, "proceso_id": external_process_id(db.get(Proceso, h.proceso_id)) if h.proceso_id else None,
                    "mano": h.mano, "dedo": h.dedo,
                    "plantilla_b64": h.plantilla_b64, "estado": h.estado_consistencia,
                    "referencia": h.es_referencia,
                    "imagen_b64": exam_day.image_b64(h)})
            records = []
            for person, _ in rows:
                item = exam_day.candidate(db, tenant_id, pid, person)
                cached = db.get(ExamLocalPhoto, (tenant_id, pid, person.documento))
                if cached and not item["foto_b64"]:
                    item["foto_b64"] = cached.foto_b64
                records.append(dict(item, huellas=prints.get(person.id, []),
                                    incidente=bool(exam_day.pending_incident(db, tenant_id, pid, person.id))))

            def add_photo(item):
                if not item["foto_b64"] or not item["modalidad"]:
                    try:
                        profile = admission_profile(code, item["dni"], actor) or {}
                        if not item["foto_b64"]:
                            item["foto_b64"] = fetch_photo(profile.get("foto_url"))
                        item["programa"] = item["programa"] or profile.get("programa", "")
                        item["modalidad"] = item["modalidad"] or profile.get("modalidad", "")
                    except HTTPException:
                        pass
                return item

            for item in pool.map(add_photo, records):
                if not item["foto_b64"]:
                    raise HTTPException(409, f"Falta la foto obligatoria del postulante {item['dni']}; no se preparó el paquete.")
                process_prints = [h for h in item["huellas"] if h["proceso_id"] == external_process_id(process)]
                if not process_prints:
                    raise HTTPException(409, f"El postulante {item['dni']} no tiene huellas del proceso para validar asistencia.")
                missing_image = next((h for h in item["huellas"] if not h.get("imagen_b64")), None)
                if missing_image:
                    raise HTTPException(409, f"Falta la imagen original de la huella {missing_image['id']} del postulante {item['dni']}; no se preparó el paquete.")
                if item["foto_b64"] and not db.get(ExamLocalPhoto, (tenant_id, pid, item["dni"])):
                    db.add(ExamLocalPhoto(inquilino_id=tenant_id, proceso_id=pid, documento=item["dni"],
                                          foto_b64=item["foto_b64"]))
                status = db.get(AdmissionStatus, (tenant_id, pid, item["dni"]))
                if status and not status.programa and item["programa"]:
                    status.programa = item["programa"]
                yield item


@admin_router.post("/{pid}/padron")
def export_roster(pid: int, user: str = Form(...), password: str = Form(..., max_length=128),
                  actor=Depends(exam_admin), db=Depends(get_db)):
    tid = actor["tenant_id"]
    public_pid = pid
    pid = local_process_id(db, tid, pid)
    process = exam_day.process(db, tid, pid)
    operator = db.get(LocalExamOperator, (tid, pid, username(user)))
    authenticate(operator, password)
    if not exam_day.eligible_persons(db, tid, pid).first():
        raise HTTPException(409, "No hay postulantes inscritos para preparar el paquete.")
    tenant = db.get(Inquilino, tid)
    package = ExamPackage(id=str(uuid4()), inquilino_id=tid, proceso_id=pid, usuario=operator.usuario)
    key = exam_packages.result_key(package.id, tid, public_pid, operator.usuario)
    manifest = {"version": 1, "paquete_id": package.id, "proceso_id": public_pid, "codigo": process.codigo,
                "proceso": process.nombre,
                "usuario": operator.usuario, "operador": operator.nombre, "umbral": get_tenant_config(tenant)["umbral"],
                "clave_resultados": base64.b64encode(key).decode()}
    with NamedTemporaryFile(suffix=".zip", delete=False) as temp:
        path = temp.name
    try:
        count, photos, prints = exam_packages.create_roster(path, password, manifest,
                                                            roster_candidates(db, tid, process, actor))
        db.add(package)
        db.commit()
    except Exception:
        os.unlink(path)
        raise
    return FileResponse(path, media_type="application/zip", filename=f"padron-{process.codigo}-{operator.usuario}.zip",
                        headers={"X-Exam-Candidates": str(count), "X-Exam-Photos": str(photos),
                                 "X-Exam-Fingerprints": str(prints)},
                        background=BackgroundTask(os.unlink, path))


@admin_router.post("/{pid}/paquete-local")
def export_offline_bundle(pid: int, actor=Depends(exam_admin), db=Depends(get_db)):
    tid = actor["tenant_id"]
    public_pid = pid
    pid = local_process_id(db, tid, pid)
    process = exam_day.process(db, tid, pid)
    operators = db.query(LocalExamOperator).filter_by(inquilino_id=tid, proceso_id=pid, activo=True).all()
    if not operators:
        raise HTTPException(409, "Registre operadores locales activos antes de preparar los datos.")
    if not exam_day.eligible_persons(db, tid, pid).first():
        raise HTTPException(409, "No hay postulantes inscritos para preparar el paquete.")
    installer = Path(__file__).resolve().parent.parent / "distribucion/AdmisionBiometrica-win-x86.zip"
    if not installer.is_file():
        raise HTTPException(404, "El paquete de Windows no está disponible en este servidor.")

    tenant = db.get(Inquilino, tid)
    manifest = {"version": 7, "proceso_id": public_pid, "codigo": process.codigo, "proceso": process.nombre,
                "umbral": get_tenant_config(tenant)["umbral"]}
    accounts = []
    for operator in operators:
        package_id = str(uuid4())
        key = exam_packages.result_key(package_id, tid, public_pid, operator.usuario)
        accounts.append((operator.usuario, operator.clave, {
            "paquete_id": package_id, "usuario": operator.usuario, "operador": operator.nombre,
            "clave_resultados": base64.b64encode(key).decode(), "rol": operator.rol,
        }))
        db.add(ExamPackage(id=package_id, inquilino_id=tid, proceso_id=pid, usuario=operator.usuario))

    with NamedTemporaryFile(suffix=".zip", delete=False) as temp:
        path = temp.name
    try:
        with TemporaryDirectory() as work:
            roster = Path(work) / "padron-examen.sqlite"
            count, photos, prints, images = exam_packages.create_sqlite_roster(
                roster, manifest, roster_candidates(db, tid, process, actor), accounts)
            with ZipFile(installer) as source, ZipFile(path, "w") as bundle:
                for entry in source.infolist():
                    with source.open(entry) as original, bundle.open(entry, "w", force_zip64=True) as copy:
                        shutil.copyfileobj(original, copy)
                bundle.write(roster, roster.name)
                # El padrón conserva las imágenes cifradas en SQLite; también se entregan
                # como carpeta real para que el paquete offline incluya el archivo completo.
                with closing(sqlite3.connect(f"file:{roster.as_posix()}?mode=ro", uri=True)) as roster_db:
                    for image_path, encrypted_image in roster_db.execute(
                            "SELECT ruta, datos FROM imagenes_huellas ORDER BY ruta"):
                        bundle.writestr(image_path, encrypted_image)
        db.commit()
    except Exception:
        os.unlink(path)
        raise
    return FileResponse(path, media_type="application/zip", filename=f"Biometrico-Huellas-{process.codigo}.zip",
                        headers={"X-Exam-Candidates": str(count), "X-Exam-Photos": str(photos),
                                 "X-Exam-Fingerprints": str(prints), "X-Exam-Fingerprint-Images": str(images),
                                 "X-Exam-Operators": str(len(accounts))},
                        background=BackgroundTask(os.unlink, path))


class OfflineAttendance(BaseModel):
    id: UUID
    dni: str
    fecha: datetime
    canal: str
    mano: str = ""
    dedo: str = ""
    captura_b64: str | None = None
    condicion: Literal["verificada", "validacion_manual"] = "verificada"
    motivo: str = ""


class OfflineExamFingerprint(BaseModel):
    id: UUID
    dni: str = Field(pattern=r"^\d{8}$")
    fecha: datetime
    mano: str
    dedo: str
    captura_b64: str = Field(min_length=1, max_length=14 * 1024 * 1024)


class OfflineIncident(BaseModel):
    id: UUID
    dni: str = ""
    fecha: datetime
    estado: str = Field(min_length=1, max_length=60)
    motivo: str = Field(min_length=1, max_length=1000)
    usuario: str
    captura_b64: str = Field(min_length=1, max_length=14 * 1024 * 1024)
    resultado_json: str | None = None
    resolucion: str | None = None
    resolucion_motivo: str | None = None
    mano: str = ""
    dedo: str = ""


class OfflineAssignment(BaseModel):
    dni: str
    datos: dict


def import_attendance(db, package, tenant, record):
    tid, pid = package.inquilino_id, package.proceso_id
    if record.fecha.utcoffset() is None or record.canal not in ("puerta", "biometrica"):
        raise ValueError("Fecha o canal de asistencia no válido.")
    person = scoped_person(db, tid, pid, record.dni)
    actor = "local:" + package.usuario
    db.query(Persona.id).filter_by(id=person.id, inquilino_id=tid).with_for_update().one()
    if exam_day.pending_incident(db, tid, pid, person.id):
        raise HTTPException(409, "El postulante tiene un incidente de identidad pendiente.")
    control_id = None
    attendance_condition = record.condicion
    if attendance_condition == "validacion_manual" and (not record.motivo.strip() or len(record.motivo) > 1000):
        raise ValueError("La asistencia manual requiere un motivo válido.")
    if record.canal == "biometrica":
        if not record.captura_b64 or record.mano not in exam_day.HANDS or record.dedo not in exam_day.FINGERS:
            raise ValueError("Falta la captura biométrica o su posición.")
        control_id = str(record.id)
        old = db.get(ExamAttempt, control_id)
        if old is not None:
            if (old.inquilino_id, old.proceso_id, old.persona_id, old.actor, old.estado) != (
                    tid, pid, person.id, actor,
                    "verificada_usb" if attendance_condition == "verificada" else "asistencia_manual"):
                raise ValueError("Identificador de captura ya utilizado.")
            return False, False
        capture = base64.b64decode(record.captura_b64, validate=True)
        validate_file(tenant, capture)
        if attendance_condition == "verificada":
            result = exam_day.evaluate(db, tenant, pid, capture, None, None, actor,
                                       expected_dni=record.dni, save=False)
            if result["estado"] != "verificado":
                raise HTTPException(409, "La captura del paquete no se pudo verificar en el servidor.")
            attempt_state = "verificada_usb"
            attempt_result = {"estado": "verificada_usb"}
            mano, dedo = result["mano"], result["dedo"]
        else:
            attempt_state = "asistencia_manual"
            attempt_result = {"estado": attempt_state, "mensaje": record.motivo.strip(), "operador_local": package.usuario}
            mano, dedo = record.mano, record.dedo
        db.add(ExamAttempt(id=control_id, inquilino_id=tid, proceso_id=pid, persona_id=person.id,
                           documento_declarado=record.dni, mano=mano, dedo=dedo,
                           estado=attempt_state, captura_b64=save_exam_capture(capture, tid, person.id, control_id), evidencia="{}",
                           resultado=attempt_result, motivo=record.motivo.strip() or None, actor=actor,
                           fecha=min(record.fecha, datetime.now(timezone.utc))))
        db.flush()
    result = exam_day.add_attendance(db, tid, pid, person.id, record.canal, attendance_condition, actor,
                                    control_id, min(record.fecha, datetime.now(timezone.utc)))
    return not result["ya_registrada"], control_id is not None


def import_incident(db, package, tenant, record):
    tid, pid = package.inquilino_id, package.proceso_id
    if record.fecha.utcoffset() is None or record.usuario != package.usuario:
        raise ValueError("Fecha u operador del incidente local no válido.")
    if record.mano and record.mano not in exam_day.HANDS:
        raise ValueError("Mano del incidente no válida.")
    if record.dedo and record.dedo not in exam_day.FINGERS:
        raise ValueError("Dedo del incidente no válido.")
    person = scoped_person(db, tid, pid, record.dni) if record.dni else None
    control_id = str(record.id)
    actor = "local:" + package.usuario
    old = db.get(ExamAttempt, control_id)
    if old is not None:
        if (old.inquilino_id, old.proceso_id, old.actor) != (tid, pid, actor):
            raise ValueError("Identificador de control ya utilizado.")
        return False
    capture = base64.b64decode(record.captura_b64, validate=True)
    validate_file(tenant, capture)
    try:
        result = json.loads(record.resultado_json) if record.resultado_json else {"estado": record.estado, "mensaje": record.motivo}
    except (ValueError, TypeError):
        result = {"estado": record.estado, "mensaje": record.motivo}
    if record.resolucion:
        result["resolucion_local"] = {"decision": record.resolucion, "motivo": record.resolucion_motivo or ""}
    db.add(ExamAttempt(id=control_id, inquilino_id=tid, proceso_id=pid,
        persona_id=person.id if person else None, documento_declarado=record.dni or None,
        mano=record.mano, dedo=record.dedo, estado=record.estado,
        captura_b64=save_exam_capture(capture, tid, person.id if person else None, control_id),
        evidencia="{}", resultado=result, motivo=record.motivo, actor=actor,
        fecha=min(record.fecha, datetime.now(timezone.utc))))
    db.flush()
    return True


def import_assignment(db, package, record):
    tid, pid = package.inquilino_id, package.proceso_id
    person = scoped_person(db, tid, pid, record.dni)
    values = record.datos
    names = values.get("nombres")
    program = str(values.get("programa", "")).strip()
    building = str(values.get("pabellon", "")).strip()
    room = str(values.get("aula", "")).strip()
    if not isinstance(names, str) or not same_name(names, f"{person.nombres} {person.apellidos}"):
        raise ValueError("Los nombres de distribución no corresponden al inscrito.")
    if not program or len(program) > 250 or not building or len(building) > 120 or not room or len(room) > 120:
        raise ValueError("Datos de distribución local incompletos o demasiado largos.")
    assignment = db.query(ExamAssignment).filter_by(inquilino_id=tid, proceso_id=pid, persona_id=person.id).first()
    if assignment is None:
        assignment = ExamAssignment(inquilino_id=tid, proceso_id=pid, persona_id=person.id,
            nombres=names, programa=program, pabellon=building, aula=room,
            lote="offline:" + str(package.id), cargado_por="local:" + package.usuario)
        db.add(assignment)
    else:
        assignment.nombres, assignment.programa = names, program
        assignment.pabellon, assignment.aula = building, room


@admin_router.post("/{pid}/resultados")
def import_results(pid: int, request: Request, archivo: UploadFile = File(...), actor=Depends(exam_admin), db=Depends(get_db),
                   operador: Annotated[str | None, Form(max_length=64)] = None):
    tid = actor["tenant_id"]
    public_pid = pid
    pid = local_process_id(db, tid, pid)
    exam_day.process(db, tid, pid)
    tenant = db.get(Inquilino, tid)
    selected_operator = username(operador) if operador is not None else None
    try:
        with ZipFile(archivo.file) as archive:
            if archive.getinfo("paquete").file_size != 36:
                raise ValueError("Identificador de paquete invalido.")
            package_id = str(UUID(archive.read("paquete").decode("ascii")))
            package = db.get(ExamPackage, package_id)
            if package is None or (package.inquilino_id, package.proceso_id) != (tid, pid):
                raise ValueError("El paquete no pertenece a este proceso.")
            if selected_operator is not None and package.usuario != selected_operator:
                raise HTTPException(422, "El ZIP no pertenece al operador seleccionado.")
            key = exam_packages.result_key(package_id, tid, public_pid, package.usuario)
            entries = sorted(name for name in archive.namelist() if name.startswith("huellas-examen/"))
            try:
                manifest = json.loads(exam_packages.read_entry(archive, "huellas-examen.json", key))
            except InvalidTag:
                # Paquetes emitidos antes de unificar el ID usaban la clave local interna.
                key = exam_packages.result_key(package_id, tid, package.proceso_id, package.usuario)
                manifest = json.loads(exam_packages.read_entry(archive, "huellas-examen.json", key))
            if (not isinstance(manifest, list) or not all(isinstance(name, str) for name in manifest)
                    or sorted(manifest) != entries or len(set(entries)) != len(entries)):
                raise ValueError("El paquete de huellas de examen esta incompleto.")
            if set(archive.namelist()) != {"paquete", "huellas-examen.json", *entries}:
                raise ValueError("El paquete debe contener unicamente huellas biometricas de examen.")
            from .api import _enroll_core
            from .services.fingerprint import compute_signature, extract_template
            cfg = get_tenant_config(tenant)
            inserted = duplicates = rejected = 0
            for name in entries:
                record = OfflineExamFingerprint.model_validate_json(exam_packages.read_entry(archive, name, key))
                if name != f"huellas-examen/{record.id}.json":
                    raise ValueError("El identificador de huella no coincide.")
                if record.fecha.utcoffset() is None or record.mano not in exam_day.HANDS or record.dedo not in exam_day.FINGERS:
                    raise ValueError("Fecha o posicion de huella no valida.")
                try:
                    client_uuid = str(uuid5(UUID(package_id), f"examen:{record.id}"))
                    old = db.query(Huella).filter_by(inquilino_id=tid, client_uuid=client_uuid).first()
                    if old is not None:
                        duplicates += 1
                        continue
                    person = scoped_person(db, tid, pid, record.dni)
                    capture = base64.b64decode(record.captura_b64, validate=True)
                    validate_file(tenant, capture)
                    template = extract_template(capture, cfg["dpi_defecto"])
                    signature = compute_signature(template)
                    existing_finger = db.query(Huella).filter_by(inquilino_id=tid, persona_id=person.id,
                        proceso_id=pid, etapa="Examen", mano=record.mano, dedo=record.dedo).first()
                    if existing_finger is not None:
                        if existing_finger.firma == signature:
                            duplicates += 1
                        else:
                            rejected += 1
                        continue
                    result = _enroll_core(db, tenant, request,
                        audit_endpoint=f"/v2/exam-transfer/{public_pid}/resultados", documento=record.dni,
                        proceso_id=public_pid, etapa="Examen", mano=record.mano, dedo=record.dedo,
                        template_b64=template, firma=signature, raw_bytes=capture,
                        imagen_b64=record.captura_b64, client_uuid=client_uuid)
                    if result.get("idempotente"):
                        duplicates += 1
                    else:
                        inserted += 1
                except HTTPException as exc:
                    if exc.status_code not in (409, 422):
                        raise
                    rejected += 1
            db.commit()
    except (BadZipFile, InvalidTag, ValidationError, ValueError, KeyError, OSError, binascii.Error) as exc:
        db.rollback()
        raise HTTPException(422, "El archivo de huellas no es valido o no corresponde al proceso.") from exc
    return {"huellas_nuevas": inserted, "duplicadas": duplicates, "procesadas": len(entries), "rechazadas": rejected}
