"""Reglas de asistencia y comparación histórica, independientes de la interfaz."""
import base64
import json
from collections import defaultdict
from datetime import datetime, timezone
from uuid import uuid4

from fastapi import HTTPException
from sqlalchemy.orm import Session

from ..config import get_tenant_config
from ..exam_models import AdmissionStatus, ExamAssignment, ExamAttempt, ExamAttendance
from ..models import Huella, Inscripcion, Persona, Proceso
from .fingerprint import extract_template, verify_templates_with_threshold, score_exam_templates
from .capture_storage import save_exam_capture, storage_root

BAD_STATES = ("rechazado", "observado", "inconsistente")
HANDS = ("derecha", "izquierda")
FINGERS = ("pulgar", "indice", "medio", "anular", "menique")


def process(db, tenant_id, process_id):
    item = db.query(Proceso).filter_by(id=process_id, inquilino_id=tenant_id).first()
    if item is None:
        raise HTTPException(404, "Proceso no encontrado.")
    if item.estado != "activo":
        raise HTTPException(409, "El proceso está archivado.")
    return item


def enrolled(db, tenant_id, process_id, person_id):
    return db.query(Inscripcion).filter_by(inquilino_id=tenant_id, proceso_id=process_id, persona_id=person_id).first()


def eligible_persons(db, tenant_id, process_id):
    # Prueba local solicitada: validar solo el mismo proceso, sin exigir estado
    # de AdmisiÃ³n ni de inscripción.
    return (db.query(Persona.id)
            .join(Inscripcion, (Inscripcion.inquilino_id == Persona.inquilino_id)
                  & (Inscripcion.persona_id == Persona.id)
                  & (Inscripcion.proceso_id == process_id))
            .filter(Persona.inquilino_id == tenant_id, Inscripcion.inquilino_id == tenant_id,
                    Inscripcion.proceso_id == process_id))


def assignment(db, tenant_id, process_id, person_id):
    return db.query(ExamAssignment).filter_by(inquilino_id=tenant_id, proceso_id=process_id, persona_id=person_id).first()


def candidate(db, tenant_id, process_id, person):
    p = process(db, tenant_id, process_id)
    a = assignment(db, tenant_id, process_id, person.id)
    status = db.get(AdmissionStatus, (tenant_id, process_id, person.documento))
    return {"persona_id": person.id, "dni": person.documento,
            "nombres": f"{person.nombres} {person.apellidos}".strip(),
            "proceso": p.nombre, "proceso_id": int(p.codigo), "codigo_proceso": p.codigo,
            "estado_admision": status.estado if status else "Pendiente de consulta",
            "programa": ((a.programa or "").strip() if a else "") or (status.programa if status else "") or "",
            "pabellon": a.pabellon if a else "Sin asignación en Excel",
            "aula": a.aula if a else "Sin asignación en Excel",
            "asiento": (a.asiento or "") if a else "",
            "modalidad": (a.modalidad or "") if a else "",
            "foto_b64": a.foto_b64 if a else None, "asignado": a is not None,
            "foto_disponible": bool(a and a.foto_b64)}


def registration_fingerprints(db, tenant_id, process_id, person_id, hand=None):
    query = db.query(Huella).filter_by(inquilino_id=tenant_id, proceso_id=process_id, persona_id=person_id)
    if hand:
        query = query.filter_by(mano=hand)
    rows = query.order_by(Huella.fecha_creacion.desc(), Huella.id.desc()).all()
    selected, seen = [], set()
    for row in rows:
        key = (row.mano, row.dedo)
        if key in seen:
            continue
        seen.add(key)
        selected.append({"id": row.id, "mano": row.mano, "dedo": row.dedo,
                         "imagen_b64": image_b64(row)})
        if len(selected) == 2:
            break
    return selected


def attendance_dict(item, duplicate=False, capture_updated=False):
    return {"id": item.id, "canal": item.canal, "condicion": item.condicion,
            "fecha": item.fecha.isoformat(), "actor": item.actor, "ya_registrada": duplicate,
            "captura_actualizada": capture_updated}


def add_attendance(db, tenant_id, process_id, person_id, channel, condition, actor, control_id=None, captured_at=None):
    # Todas las entradas para una persona se serializan antes de consultar el índice único.
    db.query(Persona).filter_by(id=person_id, inquilino_id=tenant_id).with_for_update().one()
    if not eligible_persons(db, tenant_id, process_id).filter(Persona.id == person_id).first():
        raise HTTPException(409, "El DNI no está inscrito en este proceso.")
    old = db.query(ExamAttendance).filter_by(inquilino_id=tenant_id, proceso_id=process_id,
                                          persona_id=person_id, canal=channel).with_for_update().first()
    if old:
        capture_updated = False
        if channel == "biometrica" and control_id and control_id != old.control_id:
            dates = dict(db.query(ExamAttempt.id, ExamAttempt.fecha)
                         .filter(ExamAttempt.id.in_([control_id, old.control_id])).with_for_update().all())
            previous_date = dates.get(old.control_id)
            new_date = dates[control_id]
            if previous_date is None or new_date >= previous_date:
                old.control_id = control_id
                capture_updated = True
        return attendance_dict(old, True, capture_updated)
    row = ExamAttendance(inquilino_id=tenant_id, proceso_id=process_id, persona_id=person_id,
                         canal=channel, condicion=condition, actor=actor, control_id=control_id,
                         fecha=captured_at or datetime.now(timezone.utc))
    db.add(row)
    db.flush()
    return attendance_dict(row)


def pending_incident(db, tenant_id, process_id, person_id):
    return db.query(ExamAttempt).filter(
        ExamAttempt.inquilino_id == tenant_id, ExamAttempt.proceso_id == process_id,
        ExamAttempt.persona_id == person_id, ExamAttempt.estado.in_((
            "discrepancia_historica", "historial_por_revisar", "discrepancia_identidad", "incidente_identidad", "suplantacion_confirmada")),
    ).first()


def compare_history(probe, current, historical, threshold, scores=None):
    groups = defaultdict(list)
    details = []
    for h in historical:
        score = scores[h.id] if scores is not None else verify_templates_with_threshold(probe, h.plantilla_b64, threshold)["score"]
        row = {"huella_id": h.id, "proceso_id": h.proceso_id, "mano": h.mano, "dedo": h.dedo,
               "fecha": h.fecha_creacion.isoformat(), "score": score, "coincide": score >= threshold,
               "referencia": h.es_referencia, "estado": h.estado_consistencia}
        details.append(row)
        groups[h.proceso_id].append(row)
    conflicts = [g for g in groups.values() if not any(h["coincide"] for h in g)]
    if conflicts:
        # Una captura aislada sin validar exige revisión, pero no se acusa suplantación.
        reliable = any(len(g) >= 2 or any(h["referencia"] or h["estado"] == "consistente" for h in g)
                       for g in conflicts)
        return "discrepancia_historica" if reliable else "historial_por_revisar", details
    return "consistente" if details else "sin_antecedentes", details


def evaluate(db: Session, tenant, process_id, image, hand, finger, actor, dni=None, *, expected_dni=None, save=True):
    process(db, tenant.id, process_id)
    if dni and (hand not in HANDS or finger not in FINGERS):
        raise HTTPException(422, "Seleccione mano y dedo válidos.")
    if not dni:
        hand, finger = "", ""
    eligible = eligible_persons(db, tenant.id, process_id)
    if expected_dni and not eligible.filter(Persona.documento == expected_dni).first():
        raise HTTPException(409, "El DNI no está inscrito en este proceso.")
    person = None
    if dni:
        person = db.query(Persona).filter(Persona.inquilino_id == tenant.id, Persona.documento == dni,
                                          Persona.id.in_(eligible.statement)).first()
        if person is None:
            raise HTTPException(409, "El DNI no está inscrito en este proceso.")
    threshold = float(get_tenant_config(tenant)["umbral"])
    probe = extract_template(image)
    # La identificación inicial descubre el dedo; el contraste histórico sí exige el mismo dedo/mano.
    prints = db.query(Huella).filter(Huella.inquilino_id == tenant.id,
                                   Huella.persona_id.in_(eligible.statement),
                                   ~Huella.estado_consistencia.in_(BAD_STATES)).all()
    score_map = score_exam_templates(probe, prints)
    scores = [(h, score_map[h.id]) for h in prints]
    current = [(h, s) for h, s in scores if h.proceso_id == process_id and s >= threshold
               and (not dni or (h.mano == hand and h.dedo == finger))]
    current.sort(key=lambda pair: pair[1], reverse=True)
    identities = {h.persona_id for h, s in current}
    if not dni and current:
        person = db.get(Persona, current[0][0].persona_id)
        hand, finger = current[0][0].mano, current[0][0].dedo
        if expected_dni and person.documento != expected_dni:
            raise HTTPException(409, "La huella no corresponde al DNI ingresado.")

    result = {"estado": "sin_coincidencia", "mensaje": "Sin coincidencia. Ingrese DNI, mano y dedo para revisión manual.",
              "threshold": threshold, "comparaciones": [], "candidato": None, "asistencia": None,
              "coincidencias_otras_personas": [], "huella_coincidente_id": None}
    result.update(mano=hand, dedo=finger)
    reference_images = {}
    if person:
        db.query(Persona).filter_by(id=person.id, inquilino_id=tenant.id).with_for_update().one()
        result["candidato"] = candidate(db, tenant.id, process_id, person)
        own_current = [(h, s) for h, s in current if h.persona_id == person.id]
        other = [(h, s) for h, s in scores if s >= threshold and h.persona_id != person.id]
        if other or len(identities) > 1:
            result["estado"] = "discrepancia_identidad"
            result["mensaje"] = "La huella coincide con otra identidad. Comuníquese con el personal responsable. Guarde el incidente como evidencia."
            for h, score in other:
                owner = db.get(Persona, h.persona_id)
                result["coincidencias_otras_personas"].append({"dni": owner.documento, "huella_id": h.id,
                                                               "proceso_id": int(db.get(Proceso, h.proceso_id).codigo)
                                                               if h.proceso_id else None, "score": score})
                reference_images[str(h.id)] = image_b64(h)
        else:
            historical = [h for h in prints if h.persona_id == person.id and h.proceso_id != process_id
                          and h.mano == hand and h.dedo == finger]
            state, details = compare_history(probe, own_current, historical, threshold, score_map)
            result["comparaciones"] = details
            for row in details:
                previous_process = db.get(Proceso, row["proceso_id"]) if row["proceso_id"] else None
                row["proceso_id"] = int(previous_process.codigo) if previous_process else None
                row["proceso"] = previous_process.nombre if previous_process else "Padrón / sin proceso"
            if own_current:
                matched, score = own_current[0]
                result.update(huella_coincidente_id=matched.id, score=score)
                reference_images[str(matched.id)] = image_b64(matched)
                result["estado"] = "verificado" if state in ("consistente", "sin_antecedentes") else state
                result["historial"] = state
            elif state in ("discrepancia_historica", "historial_por_revisar"):
                result["estado"] = state
            elif details and not any(row["coincide"] for row in details):
                result["estado"] = "historial_por_revisar"
            elif dni:
                result["estado"] = "validacion_manual_pendiente"
            for h in historical:
                reference_images[str(h.id)] = image_b64(h)
            if result["estado"] in ("discrepancia_historica", "historial_por_revisar"):
                result["mensaje"] = "Diferencias con el historial del mismo DNI, mano y dedo. Comuníquese con el responsable. La asistencia no se confirma."
            elif result["estado"] == "verificado":
                result["mensaje"] = "Identidad verificada e inscripción confirmada."
            else:
                result["mensaje"] = "DNI inscrito, sin coincidencia actual. Requiere motivo y confirmación manual; no reemplaza la huella de inscripción."
        previous = pending_incident(db, tenant.id, process_id, person.id)
        if previous and result["estado"] == "verificado":
            result["estado"] = "incidente_identidad"
            result["mensaje"] = "Existe un incidente de identidad pendiente. Comuníquese con el responsable; no se registra asistencia automática."

    if not save:
        return result
    control_id = str(uuid4())
    person_id = person.id if person else None
    attempt = ExamAttempt(id=control_id, inquilino_id=tenant.id, proceso_id=process_id,
                          persona_id=person_id, documento_declarado=dni,
                          mano=hand, dedo=finger, estado=result["estado"],
                          captura_b64=save_exam_capture(image, tenant.id, person_id, control_id),
                          evidencia=json.dumps(reference_images), resultado=public_snapshot(result), actor=actor)
    if result["candidato"] and result["candidato"].get("foto_b64"):
        reference_images["foto_inscripcion"] = result["candidato"]["foto_b64"]
        attempt.evidencia = json.dumps(reference_images)
    if result["estado"] == "verificado":
        db.query(Persona).filter_by(id=person.id, inquilino_id=tenant.id).with_for_update().one()
    db.add(attempt)
    db.flush()
    if result["estado"] == "verificado":
        result["asistencia"] = add_attendance(db, tenant.id, process_id, person.id, "biometrica",
                                              "verificada", actor, attempt.id)
    result["control_id"] = attempt.id
    attempt.resultado = public_snapshot(result)
    db.commit()
    return dict(result, referencias=reference_images)


def public_snapshot(result):
    snapshot = json.loads(json.dumps(result))
    if snapshot.get("candidato"):
        snapshot["candidato"]["foto_b64"] = None
    return snapshot


def image_b64(h):
    if h.imagen_b64:
        return h.imagen_b64
    if h.imagen_path:
        from .crypto import decrypt_bytes
        root = storage_root()
        path = (root / h.imagen_path).resolve()
        if path.is_relative_to(root) and path.is_file():
            raw = path.read_bytes()
            if not raw.startswith((b"\xff\xd8\xff", b"\x89PNG", b"BM")):
                raw = decrypt_bytes(raw)
            return base64.b64encode(raw).decode()
    return None
