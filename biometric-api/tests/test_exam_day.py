"""Pruebas aisladas: no leen ni escriben la base local ni consultan Admisión."""
import io
import asyncio
import json
import os
import sqlite3
from contextlib import closing
import unittest
from datetime import datetime, timedelta, timezone
from uuid import uuid4
from tempfile import TemporaryDirectory
from unittest.mock import patch
from zipfile import ZipFile

from fastapi import HTTPException, Request, Response, UploadFile
from sqlalchemy import create_engine
from sqlalchemy.orm import Session

from app.db import Base
from app.models import Inquilino, Persona, Proceso, Inscripcion, Huella
from app.exam_models import AdmissionStatus, ExamAssignment, ExamAttendance, ExamAttempt
from app.exam_api import AdmissionStatusBody, admission_statuses, check_admission_status, refresh_admission_statuses, get_candidate
from app.exam_api import preview, commit_distribution, CommitImport, template, door, DoorBody, manual, ManualBody, resolve, ResolveBody
from app.exam_api import get_attendee_capture, list_attendee_captures, manual_attendance, ManualAttendanceBody
from app.exam_api import PendingManualAttendanceBody, attendance_captures, attendance_counts, sync_manual_attendance
from app.exam_auth import create_session, exam_admin, exam_user, exchange_session, remote_json
from app.exam_transfer import OperatorBody, export_offline_bundle, export_roster, import_results, save_operator
from app.biometric_lookup import LookupBody, lookup, lookup_tenant
from app.exam_transfer_models import ExamLocalPhoto
from app.services import exam_packages
from app.services.exam_import import read_xlsx
from app.services import exam_day as service
from app.config import settings
from app.migrate_exam_captures import migrate
from app.services.capture_storage import exam_capture_b64, storage_root


class MemoryRedis:
    def __init__(self):
        self.values = {}

    def setex(self, key, ttl, value):
        self.values[key] = value

    def get(self, key):
        return self.values.get(key)

    def delete(self, key):
        self.values.pop(key, None)


def workbook(rows):
    source = template(actor={"role": 1}).body
    stream = io.BytesIO()
    from xml.sax.saxutils import escape
    with ZipFile(io.BytesIO(source)) as original, ZipFile(stream, "w") as output:
        for entry in original.infolist():
            content = original.read(entry.filename)
            if entry.filename.endswith("sheet1.xml"):
                extra = "".join('<row r="%d">%s</row>' % (number, "".join(
                    f'<c r="{col}{number}" t="inlineStr"><is><t>{escape(value)}</t></is></c>'
                    for col, value in zip("ABCDE", row))) for number, row in enumerate(rows, 2))
                content = content.replace(b"</sheetData>", extra.encode() + b"</sheetData>")
            output.writestr(entry.filename, content)
    return stream.getvalue()


class ExamTests(unittest.TestCase):
    def test_desktop_login_uses_admission_without_tenant_key(self):
        from app.exam_api import login
        from app.security import get_tenant
        scope = {"type": "http", "method": "POST", "path": "/v2/exam/login",
                 "headers": [], "client": ("127.0.0.1", 1234)}
        profile = {"status": True, "token": "remote", "data": {"id_rol": 2, "email": "operator@test"}}
        with patch.object(settings, "PORTAL_TENANT_ID", self.tenant.id), patch(
            "app.exam_api._get_redis"
        ) as throttle, patch("app.exam_api.remote_json", return_value=profile), patch(
            "app.exam_auth._get_redis", return_value=self.redis
        ), patch("app.security._check_rate_limit"):
            throttle.return_value.eval.return_value = 1
            result = login(Request(scope), "operator@test", "password", self.db)
            header = [(b"x-desktop-session", result["exam_token"].encode())]
            read_request = Request({**scope, "method": "GET", "path": "/v2/tenant/config", "headers": header})
            self.assertEqual(get_tenant(read_request, None, self.db).id, self.tenant.id)
            write_request = Request({**scope, "method": "PUT", "path": "/v2/tenant/config", "headers": header})
            with self.assertRaises(HTTPException) as error:
                get_tenant(write_request, None, self.db)
            self.assertEqual(error.exception.status_code, 403)
            portal_token = create_session(self.tenant.id, profile)
            portal_header = [(b"x-desktop-session", portal_token.encode())]
            with self.assertRaises(HTTPException) as error:
                get_tenant(Request({**read_request.scope, "headers": portal_header}), None, self.db)
            self.assertEqual(error.exception.status_code, 403)
            prefixed = Request({**read_request.scope, "root_path": "/biometrico/huellas",
                                "path": "/biometrico/huellas/v2/tenant/config"})
            self.assertEqual(get_tenant(prefixed, None, self.db).id, self.tenant.id)

    def test_portal_session_cookies_stay_under_proxy_prefix(self):
        from app.portal import Login, login, logout
        request = Request({"type": "http", "root_path": "/biometrico/huellas", "headers": []})
        profile = {"status": True, "token": "remote", "data": {"id_rol": 1}}
        with patch.object(settings, "PORTAL_TENANT_ID", self.tenant.id), patch(
            "app.portal._get_redis"
        ) as throttle, patch("app.portal.remote_json", return_value=profile), patch(
            "app.exam_auth._get_redis", return_value=self.redis
        ):
            throttle.return_value.eval.return_value = 1
            signed_in = login(Login(email="admin@test", password="password"), request, self.db)
            self.assertIn("Path=/biometrico/huellas/portal", signed_in.headers["set-cookie"])
            self.assertIn("Path=/biometrico/huellas/portal", logout(request).headers["set-cookie"])

    def test_portal_admin_scope_and_edit(self):
        from app.portal import (EditPerson, EditProcess, ResolveNames, administrative_audit, detail, edit,
                                edit_process, overview, people, portal_action, portal_user, processes, resolve_names)
        with patch.object(settings, "PORTAL_TENANT_ID", self.tenant.id), patch(
            "app.exam_auth._get_redis", return_value=self.redis
        ):
            anonymous = Request({"type": "http", "headers": []})
            with self.assertRaises(HTTPException) as error:
                portal_user(anonymous, self.db)
            self.assertEqual(error.exception.status_code, 401)
            with self.assertRaises(HTTPException) as error:
                portal_action(anonymous)
            self.assertEqual(error.exception.status_code, 403)

            def login_as(role):
                token = create_session(self.tenant.id, {
                    "status": True, "token": "remote", "data": {"id_rol": role, "email": "admin@test"},
                })
                return Request({"type": "http", "headers": [(b"cookie", f"biometric_portal={token}".encode())]})

            with self.assertRaises(HTTPException) as error:
                portal_user(login_as(2), self.db)
            self.assertEqual(error.exception.status_code, 403)
            actor = portal_user(login_as(1), self.db)
            self.person.nombres = self.person.apellidos = ""
            status = self.db.get(AdmissionStatus, (self.tenant.id, self.p.id, self.person.documento))
            status.nombre = self.p.nombre
            status.estado = "PENDIENTE"
            self.db.commit()
            rows = json.loads(people(q=self.person.documento, proceso=self.p.id, pagina=1, actor=actor, db=self.db).body)["filas"]
            self.assertEqual([row["id"] for row in rows], [self.person.id])
            self.assertEqual(rows[0]["nombre_mostrado"], "")
            self.assertEqual(rows[0]["nombre_inscripcion"], self.p.nombre)
            self.assertEqual(rows[0]["estado_inscripcion"], "PENDIENTE")
            self.assertEqual(json.loads(processes(actor, self.db).body)[0]["codigo"], "37")
            body = ResolveNames(proceso=self.p.id, personas=[self.person.id])
            with patch("app.portal.admission_profile", return_value={"nombres": "Examen", "apellidos": "actual"}):
                self.assertEqual(json.loads(resolve_names(body, actor, self.db).body)["actualizados"], 0)
            with patch("app.portal.admission_profile", return_value={"nombres": "Ana", "apellidos": "Pérez"}) as upstream:
                self.assertEqual(json.loads(resolve_names(body, actor, self.db).body)["actualizados"], 1)
                upstream.assert_called_once_with("37", self.person.documento, actor)
            status_body = ResolveNames(proceso=self.p.id, personas=[self.person.id], accion="inscritos")
            upstream_status = {"data": [{
                "nro_doc": self.person.documento, "nombre": self.p.nombre, "estado": "INSCRITO",
            }]}
            with patch("app.exam_api.remote_json", return_value=upstream_status) as upstream:
                self.assertEqual(json.loads(resolve_names(status_body, actor, self.db).body),
                                 {"consultados": 1, "confirmados": 1})
                upstream.assert_called_once_with("/api/v1/inscripciones/consulta-inscritos", "remote",
                                                payload={"nro_docs": [self.person.documento], "id_proceso": 37})
            before = json.loads(detail(self.person.id, actor, self.db).body)
            self.assertEqual(before["procesos"][0]["codigo"], "37")
            self.assertEqual(before["nombre_mostrado"], "Ana Pérez")
            edit(self.person.id, EditPerson(nombres=" Ana María ", apellidos="Pérez"), actor, self.db)
            self.assertEqual(self.person.nombres, "Ana María")
            self.fingerprint()
            dashboard = json.loads(overview(self.p.id, actor, self.db).body)
            self.assertEqual((dashboard["postulantes"], dashboard["inscritos"], dashboard["huellas"]), (1, 1, 1))
            self.assertEqual(sum(day["total"] for day in dashboard["actividad"]), 1)
            result = edit_process(self.p.id, EditProcess(nombre="Convocatoria", estado="archivado"), actor, self.db)
            self.assertEqual(json.loads(result.body)["codigo"], "37")
            self.assertEqual(self.p.estado, "archivado")
            changes = json.loads(administrative_audit(1, actor, self.db).body)["filas"]
            self.assertEqual({row["accion"] for row in changes}, {"actualizar_persona", "actualizar_proceso"})
            with self.assertRaises(HTTPException) as error:
                detail(self.person.id, {"tenant_id": 999}, self.db)
            self.assertEqual(error.exception.status_code, 404)

    def test_migrate_legacy_exam_capture_and_retry(self):
        control = ExamAttempt(id=str(uuid4()), inquilino_id=self.tenant.id, proceso_id=self.p.id,
                              persona_id=self.person.id, mano="derecha", dedo="indice",
                              estado="verificado", captura_b64="Y2FwdHVyZQ==",
                              evidencia="{}", resultado={}, actor="test")
        self.db.add(control)
        self.db.commit()
        self.assertEqual(migrate(self.db, batch_size=1), (1, 0))
        self.assertTrue(control.captura_b64.startswith("archivo:"))
        self.assertEqual(exam_capture_b64(control), "Y2FwdHVyZQ==")
        self.assertEqual(migrate(self.db, batch_size=1), (0, 1))

    def test_biometric_lookup_returns_images_and_status_for_requested_stage(self):
        right = self.fingerprint()
        right.etapa = "Control biométrico"
        left = self.fingerprint()
        left.mano = "izquierda"
        left.etapa = "Día del examen"
        self.fingerprint(process=self.old)
        self.db.add(ExamLocalPhoto(inquilino_id=self.tenant.id, proceso_id=self.p.id,
                                  documento=self.person.documento, foto_b64="Zm90bw=="))
        self.db.commit()
        request = Request({"type": "http", "method": "POST", "path": "/v2/biometria/consulta", "headers": []})
        response = Response()
        result = lookup(LookupBody(dni=self.person.documento, proceso_id=37, tipo="examen"),
                        request, response, self.tenant, self.db)
        self.assertEqual(result, {
            "dni": self.person.documento, "proceso_id": 37, "tipo": "examen",
            "estado": "consistente", "etapa": "examen", "foto_b64": "Zm90bw==",
            "huellas": {"derecha": None, "izquierda": {
                "dedo": "indice", "tipo": "examen", "estado": "consistente", "imagen_b64": left.imagen_b64}},
        })
        control = lookup(LookupBody(dni=self.person.documento, proceso_id=37, tipo="control_biometrico"),
                         request, Response(), self.tenant, self.db)
        self.assertEqual(control["huellas"]["derecha"], {
            "dedo": "indice", "tipo": "control_biometrico", "estado": "consistente", "imagen_b64": right.imagen_b64,
        })
        self.assertIsNone(control["huellas"]["izquierda"])
        self.assertEqual(response.headers["Cache-Control"], "no-store")
        with self.assertRaises(HTTPException) as error:
            lookup(LookupBody(dni=self.person.documento, proceso_id=36, tipo="examen"),
                   request, Response(), self.tenant, self.db)
        self.assertEqual(error.exception.status_code, 404)
        with self.assertRaises(HTTPException) as error:
            lookup_tenant(request, None, self.db)
        self.assertEqual(error.exception.status_code, 401)

    def setUp(self):
        storage = TemporaryDirectory()
        self.addCleanup(storage.cleanup)
        storage_setting = patch.object(settings, "STORAGE_DIR", storage.name)
        storage_setting.start()
        self.addCleanup(storage_setting.stop)
        self.engine = create_engine("sqlite://", connect_args={"check_same_thread": False})
        Base.metadata.create_all(self.engine)
        self.db = Session(self.engine)
        self.tenant = Inquilino(nombre="Test", clave_api_hash="test", activo=True, configuracion={"umbral": 40})
        self.db.add(self.tenant)
        self.db.flush()
        self.person = Persona(inquilino_id=self.tenant.id, documento="01234567", nombres="Ana", apellidos="Perez")
        self.p = Proceso(inquilino_id=self.tenant.id, codigo="37", nombre="Examen actual", estado="activo")
        self.old = Proceso(inquilino_id=self.tenant.id, codigo="36", nombre="Examen anterior", estado="activo")
        self.db.add_all([self.person, self.p, self.old])
        self.db.flush()
        self.db.add(Inscripcion(inquilino_id=self.tenant.id, persona_id=self.person.id, proceso_id=self.p.id))
        self.db.add(AdmissionStatus(inquilino_id=self.tenant.id, proceso_id=self.p.id,
                                    documento=self.person.documento, nombre="Convocatoria", estado="INSCRITO"))
        self.db.commit()
        self.actor = {"role": 1, "tenant_id": self.tenant.id, "email": "admin@test", "name": "Admin", "remote_token": "test"}
        self.redis = MemoryRedis()

    def tearDown(self):
        self.db.close()
        self.engine.dispose()

    def fingerprint(self, process=None, person=None, finger="indice", reference=False):
        h = Huella(inquilino_id=self.tenant.id, persona_id=(person or self.person).id,
                   proceso_id=(process or self.p).id, mano="derecha", dedo=finger,
                   plantilla_b64="template", firma="sig", estado_consistencia="consistente",
                   es_referencia=reference, imagen_b64="c25hcHNob3Q=", fecha_creacion=datetime.now(timezone.utc))
        self.db.add(h)
        self.db.commit()
        return h

    def evaluate(self, scores, dni=None):
        with patch.object(service, "extract_template", return_value="probe"), patch.object(
            service, "score_exam_templates", side_effect=lambda probe, prints: {h.id: scores.get(h.id, 0) for h in prints}):
            return service.evaluate(self.db, self.tenant, self.p.id, b"capture", "derecha", "indice", "admin@test", dni)

    def test_verified_and_duplicate_attendance(self):
        h = self.fingerprint()
        first = self.evaluate({h.id: 100})
        second = self.evaluate({h.id: 100})
        self.assertEqual(first["estado"], "verificado")
        self.assertTrue(second["asistencia"]["ya_registrada"])
        self.assertTrue(second["asistencia"]["captura_actualizada"])
        self.assertEqual(first["asistencia"]["fecha"], second["asistencia"]["fecha"])
        self.assertEqual(self.db.query(ExamAttendance).count(), 1)
        captures = list_attendee_captures(self.person.documento, self.actor, self.db)["data"]
        self.assertEqual([row["control_id"] for row in captures], [second["control_id"]])
        self.assertEqual(captures[0]["condicion"], "verificada")
        self.assertEqual(get_attendee_capture(
            self.person.documento, second["control_id"], self.actor, self.db), {"captura_b64": "Y2FwdHVyZQ=="})
        with self.assertRaises(HTTPException) as wrong_dni:
            get_attendee_capture("87654321", second["control_id"], self.actor, self.db)
        self.assertEqual(wrong_dni.exception.status_code, 404)
        self.assertEqual(list_attendee_captures(
            self.person.documento, {"tenant_id": self.tenant.id + 1}, self.db), {"data": []})

    def test_manual_attendance_capture_appears_for_attendee(self):
        capture = "iVBORw0KGgo="
        manual_attendance(self.p.id, ManualAttendanceBody(dni=self.person.documento, captura_b64=capture),
                          self.actor, self.db)
        rows = list_attendee_captures(self.person.documento, self.actor, self.db)["data"]
        self.assertEqual(len(rows), 1)
        self.assertEqual(rows[0]["condicion"], "validacion_manual")
        self.assertEqual(rows[0]["operador"], self.actor["email"])
        self.assertEqual(get_attendee_capture(
            self.person.documento, rows[0]["control_id"], self.actor, self.db), {"captura_b64": capture})
        page = attendance_captures(self.p.id, self.actor, self.db, after=0, limit=1)
        self.assertEqual([row["control_id"] for row in page["data"]], [rows[0]["control_id"]])
        self.assertIsNone(page["next"])
        self.assertEqual(attendance_captures(self.old.id, self.actor, self.db, after=0, limit=1)["data"], [])
        self.assertEqual(attendance_captures(
            self.p.id, self.actor, self.db, after=page["data"][0]["id"], limit=1)["data"], [])

    def test_replaying_pending_manual_capture_does_not_replace_newer_capture(self):
        now = datetime.now(timezone.utc)
        def packet(date):
            return PendingManualAttendanceBody(dni=self.person.documento, captura_b64="iVBORw0KGgo=",
                                               captura_id=uuid4(), capturada_en=date)
        recent = packet(now)
        older = packet(now - timedelta(minutes=1))
        first = sync_manual_attendance(self.p.id, recent, self.actor, self.db)
        second = sync_manual_attendance(self.p.id, older, self.actor, self.db)
        retry = sync_manual_attendance(self.p.id, older, self.actor, self.db)
        self.assertEqual(first["id"], second["id"])
        self.assertEqual(first["id"], retry["id"])
        self.assertFalse(retry["captura_actualizada"])
        self.assertEqual(self.db.query(ExamAttempt).count(), 2)
        self.assertEqual(self.db.query(ExamAttendance).one().control_id, str(recent.captura_id))

    def test_attendance_counts_keep_unique_people_per_operator(self):
        operator = self.actor["email"]
        other = dict(self.actor, email="otro@test")
        args = (self.db, self.tenant.id, self.p.id, self.person.id)
        service.add_attendance(*args, "puerta", "ingreso", operator)
        duplicate = service.add_attendance(*args, "puerta", "ingreso", other["email"])
        self.assertTrue(duplicate["ya_registrada"])
        service.add_attendance(*args, "biometrica", "validacion_manual", operator)
        self.db.commit()
        self.assertEqual(attendance_counts(self.p.id, self.actor, self.db),
                         {"puerta": 1, "biometrica": 1, "postulantes_unicos": 1})
        self.assertEqual(attendance_counts(self.p.id, other, self.db),
                         {"puerta": 0, "biometrica": 0, "postulantes_unicos": 0})

    def test_door_fingerprints_are_scoped_and_distinct(self):
        self.fingerprint(self.old, finger="pulgar")
        self.fingerprint(finger="indice")
        latest = self.fingerprint(finger="indice")
        second = self.fingerprint(finger="pulgar")
        other = Persona(inquilino_id=self.tenant.id, documento="99999999", nombres="Otra", apellidos="Persona")
        self.db.add(other)
        self.db.commit()
        self.fingerprint(person=other, finger="medio")
        rows = service.registration_fingerprints(self.db, self.tenant.id, self.p.id, self.person.id)
        self.assertEqual({x["id"] for x in rows}, {latest.id, second.id})
        self.assertTrue(all(x["imagen_b64"] == "c25hcHNob3Q=" for x in rows))

    def test_manual_attendance_without_capture_is_idempotent(self):
        from app.exam_api import manual_attendance
        first = manual_attendance(self.p.id, DoorBody(dni=self.person.documento), self.actor, self.db)
        second = manual_attendance(self.p.id, DoorBody(dni=self.person.documento), self.actor, self.db)
        self.assertEqual(first["condicion"], "validacion_manual")
        self.assertTrue(second["ya_registrada"])
        self.assertEqual(self.db.query(ExamAttendance).count(), 1)
        self.assertEqual(self.db.query(ExamAttempt).count(), 0)

    def test_registration_fingerprints_can_select_right_hand(self):
        right = self.fingerprint()
        left = self.fingerprint(finger="pulgar")
        left.mano = "izquierda"
        self.db.commit()
        rows = service.registration_fingerprints(self.db, self.tenant.id, self.p.id, self.person.id, "derecha")
        self.assertEqual([x["id"] for x in rows], [right.id])

    def test_manual_attendance_keeps_selected_capture(self):
        import base64
        capture = base64.b64encode(b"\x89PNG\r\n\x1a\nselected-capture").decode()
        latest = base64.b64encode(b"\x89PNG\r\n\x1a\nlatest-capture").decode()
        first = manual_attendance(self.p.id, ManualAttendanceBody(dni=self.person.documento, captura_b64=capture), self.actor, self.db)
        second = manual_attendance(self.p.id, ManualAttendanceBody(dni=self.person.documento, captura_b64=latest), self.actor, self.db)
        self.assertTrue(second["ya_registrada"])
        self.assertTrue(second["captura_actualizada"])
        self.assertEqual(first["id"], second["id"])
        self.assertEqual(self.db.query(ExamAttempt).count(), 2)
        attendance = self.db.query(ExamAttendance).one()
        attempt = self.db.get(ExamAttempt, attendance.control_id)
        self.assertEqual(exam_capture_b64(attempt), latest)
        path = storage_root() / str(self.tenant.id) / str(self.person.id) / f"examen-{attempt.id}.png"
        self.assertTrue(path.is_file())
        rows = list_attendee_captures(self.person.documento, self.actor, self.db)["data"]
        self.assertEqual([row["control_id"] for row in rows], [attendance.control_id])

    def test_verification_preserves_reference_from_other_process(self):
        from app.services import matcher
        self.fingerprint(self.old)
        with patch.object(matcher, "verify_templates_with_threshold", return_value={"matched": True, "score": 100}) as compare:
            result = matcher.verify_1_1(self.db, self.tenant.id, self.person.id, "probe", "derecha", 40)
            self.assertTrue(result["matched"])
            compare.assert_called_once()

    def test_historical_discrepancy_blocks_even_current_match(self):
        h = self.fingerprint()
        old = self.fingerprint(self.old, reference=True)
        result = self.evaluate({h.id: 100, old.id: 0})
        self.assertEqual(result["estado"], "discrepancia_historica")
        self.assertIsNone(result["asistencia"])
        self.assertEqual(self.db.query(ExamAttendance).count(), 0)
        attempt = self.db.get(ExamAttempt, result["control_id"])
        self.assertIn(str(old.id), json.loads(attempt.evidencia))
        self.assertEqual(self.db.query(Huella).count(), 2)

    def test_consistent_history_passes(self):
        h = self.fingerprint()
        old = self.fingerprint(self.old)
        self.assertEqual(self.evaluate({h.id: 90, old.id: 80})["estado"], "verificado")

    def test_other_finger_not_compared_as_discrepancy(self):
        h = self.fingerprint()
        self.fingerprint(self.old, finger="pulgar")
        self.assertEqual(self.evaluate({h.id: 90})["estado"], "verificado")

    def test_identification_discovers_finger(self):
        h = self.fingerprint(finger="pulgar")
        result = self.evaluate({h.id: 90})
        self.assertEqual(result["estado"], "verificado")
        self.assertEqual(result["dedo"], "pulgar")

    def test_automatic_search_without_hand_or_finger(self):
        h = self.fingerprint(finger="menique")
        h.mano = "izquierda"
        self.db.commit()
        with patch.object(service, "extract_template", return_value="probe"), patch.object(
            service, "score_exam_templates", return_value={h.id: 95}):
            result = service.evaluate(self.db, self.tenant, self.p.id, b"capture", None, None, "admin@test")
        self.assertEqual(result["estado"], "verificado")
        self.assertEqual((result["mano"], result["dedo"]), ("izquierda", "menique"))

    def test_pending_incident_prevents_subsequent_automatic_pass(self):
        h = self.fingerprint()
        old = self.fingerprint(self.old, reference=True)
        self.evaluate({h.id: 90, old.id: 0})
        result = self.evaluate({h.id: 90, old.id: 90})
        self.assertEqual(result["estado"], "incidente_identidad")
        self.assertEqual(self.db.query(ExamAttendance).count(), 0)

    def test_admin_resolution_keeps_evidence_without_attendance(self):
        h = self.fingerprint()
        old = self.fingerprint(self.old, reference=True)
        result = self.evaluate({h.id: 90, old.id: 0}, self.person.documento)
        attempt = self.db.get(ExamAttempt, result["control_id"])
        snapshot = attempt.evidencia
        resolve(self.p.id, ResolveBody(control_id=attempt.id, decision="error_captura", motivo="Revisado por responsable"), self.actor, self.db)
        self.assertEqual(attempt.evidencia, snapshot)
        self.assertEqual(attempt.resultado["estado"], "discrepancia_historica")
        self.assertEqual(attempt.estado, "error_captura")
        self.assertEqual(self.db.query(ExamAttendance).count(), 0)

    def test_photos_not_written_to_plain_json(self):
        self.db.add(ExamAssignment(inquilino_id=self.tenant.id, persona_id=self.person.id, proceso_id=self.p.id,
            nombres="Ana Perez", pabellon="B", aula="203", programa="Medicina", lote="test", cargado_por="admin@test", foto_b64="secret-photo"))
        self.db.commit()
        h = self.fingerprint()
        result = self.evaluate({h.id: 90})
        attempt = self.db.get(ExamAttempt, result["control_id"])
        self.assertNotIn("secret-photo", json.dumps(attempt.resultado))
        self.assertEqual(json.loads(attempt.evidencia)["foto_inscripcion"], "secret-photo")

    def test_different_identity_never_attends(self):
        h = self.fingerprint()
        other = Persona(inquilino_id=self.tenant.id, documento="87654321", nombres="Otra", apellidos="Persona")
        self.db.add(other)
        self.db.flush()
        self.db.add(Inscripcion(inquilino_id=self.tenant.id, persona_id=other.id, proceso_id=self.p.id))
        self.db.add(AdmissionStatus(inquilino_id=self.tenant.id, proceso_id=self.p.id,
                                    documento=other.documento, nombre="Convocatoria", estado="INSCRITO"))
        self.db.commit()
        foreign = self.fingerprint(self.old, person=other)
        result = self.evaluate({h.id: 90, foreign.id: 80}, self.person.documento)
        self.assertEqual(result["estado"], "discrepancia_identidad")
        with self.assertRaises(HTTPException):
            manual(self.p.id, ManualBody(control_id=result["control_id"], motivo="Revision visual", incidente=False), self.actor, self.db)
        saved = manual(self.p.id, ManualBody(control_id=result["control_id"], motivo="Contactar responsable", incidente=True), self.actor, self.db)
        self.assertEqual(saved["estado"], "incidente_identidad")
        self.assertEqual(self.db.query(ExamAttendance).count(), 0)

    def test_manual_only_after_dni_and_with_reason(self):
        self.fingerprint()
        unidentified = self.evaluate({})
        with self.assertRaises(HTTPException):
            manual(self.p.id, ManualBody(control_id=unidentified["control_id"], motivo="Revision visual", incidente=False), self.actor, self.db)
        identified = self.evaluate({}, self.person.documento)
        saved = manual(self.p.id, ManualBody(control_id=identified["control_id"], motivo="Lector no logra capturar", incidente=False), self.actor, self.db)
        self.assertEqual(saved["asistencia"]["condicion"], "validacion_manual")

    def test_no_inscription_no_manual_attendance(self):
        with self.assertRaises(HTTPException):
            self.evaluate({}, "99999999")

    def test_only_confirmed_applicants_can_be_found_or_scored(self):
        dni = self.person.documento
        h = self.fingerprint()
        body = AdmissionStatusBody(nro_docs=[dni])
        self.db.get(AdmissionStatus, (self.tenant.id, self.p.id, dni)).estado = ""
        self.db.commit()
        remote = {"data": [{"nro_doc": dni, "nombre": "Convocatoria", "estado": "PENDIENTE"}]}
        with patch("app.exam_api.remote_json", return_value=remote) as query:
            refresh_admission_statuses(self.p.id, body, self.actor, self.db)
        self.assertEqual(query.call_args.kwargs["payload"], {"nro_docs": [dni], "id_proceso": 37})
        with self.assertRaises(HTTPException):
            get_candidate(self.p.id, dni, require_assignment=False, actor=self.actor, db=self.db)
        with self.assertRaises(HTTPException):
            self.evaluate({h.id: 100}, dni)
        with patch.object(service, "extract_template"), patch.object(
                service, "score_exam_templates", side_effect=lambda probe, prints: self.assertEqual(prints, []) or {}):
            result = service.evaluate(self.db, self.tenant, self.p.id, b"capture", None, None, "admin@test")
        self.assertIsNone(result["candidato"])
        self.assertEqual(self.db.query(ExamAttendance).count(), 0)

        remote["data"][0]["estado"] = "INSCRITO"
        with patch("app.exam_api.remote_json", return_value=remote):
            refresh_admission_statuses(self.p.id, body, self.actor, self.db)
        self.assertEqual(self.evaluate({h.id: 100})["estado"], "verificado")

    def test_roster_update_uses_only_the_enrollment_endpoint(self):
        dni = self.person.documento
        remote = {"data": [{"nro_doc": dni, "nombre": "Convocatoria", "estado": "INSCRITO"}]}
        with patch("app.exam_api.remote_json", return_value=remote) as query:
            result = refresh_admission_statuses(self.p.id, AdmissionStatusBody(nro_docs=[dni]), self.actor, self.db)
        query.assert_called_once_with("/api/v1/inscripciones/consulta-inscritos", "test",
                                      payload={"nro_docs": [dni], "id_proceso": 37})
        self.assertEqual(result, remote)
        self.assertEqual(admission_statuses(self.p.id, self.actor, self.db), remote)

    def test_missing_program_is_loaded_even_when_photo_is_already_saved(self):
        dni = self.person.documento
        self.db.add(ExamAssignment(inquilino_id=self.tenant.id, proceso_id=self.p.id, persona_id=self.person.id,
                    nombres="Ana Perez", pabellon="B", aula="203", programa="", lote="test",
                    cargado_por="admin@test", foto_b64="stored-photo"))
        self.db.commit()
        with patch("app.exam_api.remote_json", return_value={"status": True, "data": {"programa": "Derecho"}}):
            result = get_candidate(self.p.id, dni, actor=self.actor, db=self.db)
        self.assertEqual(result["programa"], "Derecho")
        self.assertEqual(result["foto_b64"], "stored-photo")
        self.assertEqual(self.db.get(AdmissionStatus, (self.tenant.id, self.p.id, dni)).programa, "Derecho")

    def test_offline_bundle_includes_one_roster_for_active_operators(self):
        from cryptography.exceptions import InvalidTag

        accounts = {f"operador{i:02}": f"clave-local-operador{i:02}" for i in range(1, 51)}
        for user, password in accounts.items():
            save_operator(self.p.id, user, OperatorBody(nombre=user, password=password), self.actor, self.db)
        save_operator(self.p.id, "inactivo", OperatorBody(nombre="Inactivo", password="clave-local-inactiva",
                      activo=False), self.actor, self.db)
        with patch("app.exam_transfer.admission_profile", return_value=None):
            exported = export_offline_bundle(self.p.id, self.actor, self.db)
        try:
            with ZipFile(exported.path) as bundle:
                self.assertIn("AdmisionBiometrica.exe", bundle.namelist())
                with TemporaryDirectory() as directory:
                    path = bundle.extract("padron-examen.sqlite", directory)
                    with closing(sqlite3.connect(path)) as roster:
                        rows = roster.execute("SELECT usuario, sal, acceso FROM operadores").fetchall()
                        metadata = roster.execute("SELECT datos FROM metadatos WHERE nombre = 'proceso'").fetchone()[0]
                        self.assertEqual(roster.execute("PRAGMA integrity_check").fetchone(), ("ok",))
                    self.assertEqual({user for user, _, _ in rows}, set(accounts))
                    ids, keys = set(), set()
                    for user, salt, envelope in rows:
                        prefix = f"operadores/{user}"
                        if user == "operador01":
                            with self.assertRaises(InvalidTag):
                                exam_packages.decrypt_entry(prefix, exam_packages.password_key("incorrecta", salt), envelope)
                        access = json.loads(exam_packages.decrypt_entry(
                            prefix, exam_packages.password_key(accounts[user], salt), envelope))
                        self.assertEqual(access["usuario"], user)
                        ids.add(access["paquete_id"])
                        keys.add(access["clave_padron"])
                    self.assertEqual(len(ids), 50)
                    self.assertEqual(len(keys), 1)
                    manifest = json.loads(exam_packages.decrypt_entry("proceso", bytes.fromhex(keys.pop()), metadata))
                    self.assertEqual(manifest["version"], 3)
                    self.assertGreater(manifest["inscritos"], 0)
        finally:
            os.unlink(exported.path)

    def test_usb_roster_and_result_transfer(self):
        import base64
        from cryptography.exceptions import InvalidTag

        dni = self.person.documento
        excluded = Persona(inquilino_id=self.tenant.id, documento="99999999", nombres="Pendiente", apellidos="")
        self.db.add(excluded)
        self.db.flush()
        self.db.add(Inscripcion(inquilino_id=self.tenant.id, persona_id=excluded.id, proceso_id=self.p.id))
        self.db.commit()
        fingerprint = self.fingerprint()
        password = "clave-local-de-prueba"
        save_operator(self.p.id, "operador", OperatorBody(nombre="Operador", password=password), self.actor, self.db)
        with patch("app.exam_transfer.admission_profile", return_value={"foto_url": "foto"}), patch(
                "app.exam_transfer.fetch_photo", return_value="Zm90bw=="):
            exported = export_roster(self.p.id, "operador", password, self.actor, self.db)
        try:
            with ZipFile(exported.path) as archive:
                self.assertEqual(set(archive.namelist()), {"salt", "manifest.json", "candidatos.json", f"candidatos/{dni}.json"})
                salt = archive.read("salt")
                with self.assertRaises(InvalidTag):
                    exam_packages.read_entry(archive, "manifest.json", exam_packages.password_key("incorrecta", salt))
                roster_key = exam_packages.password_key(password, salt)
                manifest = json.loads(exam_packages.read_entry(archive, "manifest.json", roster_key))
                candidate = json.loads(exam_packages.read_entry(archive, f"candidatos/{dni}.json", roster_key))
                self.assertEqual(candidate["foto_b64"], "Zm90bw==")
                self.assertEqual(candidate["huellas"][0]["id"], fingerprint.id)
        finally:
            os.unlink(exported.path)

        result_key = base64.b64decode(manifest["clave_resultados"])
        results = io.BytesIO()
        capture = b"\x89PNG\r\n\x1a\nexample"
        with ZipFile(results, "w") as archive:
            archive.writestr("paquete", manifest["paquete_id"])
            entries = []
            for channel, document in (("puerta", dni), ("biometrica", dni), ("biometrica", dni),
                                      ("puerta", excluded.documento)):
                rid = str(uuid4())
                content = {"id": rid, "dni": document, "fecha": datetime.now(timezone.utc).isoformat(),
                           "canal": channel, "mano": "derecha", "dedo": "indice",
                           "captura_b64": base64.b64encode(capture).decode() if channel == "biometrica" else None}
                entry = f"asistencias/{rid}.json"
                entries.append(entry)
                exam_packages.write_entry(archive, entry, result_key, json.dumps(content).encode())
            exam_packages.write_entry(archive, "resultados.json", result_key, json.dumps(entries).encode())

        def upload(operator="operador"):
            return import_results(self.p.id, UploadFile(file=io.BytesIO(results.getvalue())), self.actor, self.db,
                                  operador=operator)

        with self.assertRaises(HTTPException) as error:
            upload("otro-operador")
        self.assertEqual(error.exception.status_code, 422)
        self.assertEqual(error.exception.detail, "El ZIP no pertenece al operador seleccionado.")
        self.assertEqual(self.db.query(ExamAttendance).count(), 0)

        with patch.object(service, "extract_template", return_value="probe"), patch.object(
                service, "score_exam_templates", side_effect=lambda probe, prints: {h.id: 100 for h in prints}):
            self.assertEqual(upload(), {"importadas": 2, "huellas_nuevas": 2, "procesadas": 4, "rechazadas": 1})
            self.assertEqual(upload(), {"importadas": 0, "huellas_nuevas": 0, "procesadas": 4, "rechazadas": 1})
        self.assertEqual(self.db.query(ExamAttendance).count(), 2)
        saved = list_attendee_captures(dni, self.actor, self.db)["data"]
        self.assertEqual(len(saved), 2)
        for row in saved:
            result = get_attendee_capture(dni, row["control_id"], self.actor, self.db)
            self.assertEqual(result["captura_b64"], base64.b64encode(capture).decode())

    def test_usb_roster_requires_active_account_from_the_selected_process(self):
        password = "clave-local-de-prueba"
        save_operator(self.p.id, "operador", OperatorBody(nombre="Operador", password=password,
                                                         activo=False), self.actor, self.db)
        for pid in (self.p.id, self.old.id):
            with self.assertRaises(HTTPException) as error:
                export_roster(pid, "operador", password, self.actor, self.db)
            self.assertEqual(error.exception.status_code, 401)

    def test_operator_can_check_dni_but_cannot_update_admission_roster(self):
        dni = self.person.documento
        operator = dict(self.actor, role=2)
        body = AdmissionStatusBody(nro_docs=[dni])
        with patch("app.exam_api.remote_json", return_value={"data": []}) as query:
            with self.assertRaises(HTTPException) as error:
                refresh_admission_statuses(self.p.id, body, operator, self.db)
            self.assertEqual(error.exception.status_code, 403)
            query.assert_not_called()
            result = check_admission_status(self.p.id, dni, operator, self.db)
        self.assertEqual(result["estado"], "")
        self.assertEqual(self.db.get(AdmissionStatus, (self.tenant.id, self.p.id, dni)).estado, "INSCRITO")

    def test_tenant_isolation(self):
        other = Inquilino(nombre="Other", clave_api_hash="other", activo=True, configuracion={})
        self.db.add(other); self.db.commit()
        with self.assertRaises(HTTPException):
            service.process(self.db, other.id, self.p.id)

    def test_door_requires_excel_and_is_independent(self):
        with self.assertRaises(HTTPException):
            door(self.p.id, DoorBody(dni=self.person.documento), self.actor, self.db)
        self.db.add(ExamAssignment(inquilino_id=self.tenant.id, persona_id=self.person.id, proceso_id=self.p.id,
            nombres="Ana Perez", pabellon="B", aula="203", programa="Medicina", lote="test", cargado_por="admin@test"))
        self.db.commit()
        first = door(self.p.id, DoorBody(dni=self.person.documento), self.actor, self.db)
        second = door(self.p.id, DoorBody(dni=self.person.documento), self.actor, self.db)
        self.assertEqual(first["canal"], "puerta")
        self.assertTrue(second["ya_registrada"])
        h = self.fingerprint()
        self.evaluate({h.id: 90})
        self.assertEqual(self.db.query(ExamAttendance).count(), 2)

    def test_operator_cannot_import(self):
        with self.assertRaises(HTTPException) as error:
            exam_admin(dict(self.actor, role=2))
        self.assertEqual(error.exception.status_code, 403)

    def test_login_uses_remote_role_and_missing_session_rejected(self):
        with patch("app.exam_auth._get_redis", return_value=self.redis):
            with self.assertRaises(HTTPException):
                create_session(self.tenant.id, {"status": True, "token": "remote", "data": {"id_rol": 9}})
            token = create_session(self.tenant.id, {"status": True, "token": "remote", "data": {"id_rol": 2}})
            actor = exam_user("Bearer " + token, self.tenant)
            self.assertEqual(actor["role"], 2)
            with self.assertRaises(HTTPException):
                exam_user("Bearer fabricated", self.tenant)

    def test_existing_login_can_renew_session_without_trusting_client_role(self):
        with patch("app.exam_auth._get_redis", return_value=self.redis), patch("app.exam_auth.remote_json",
                return_value={"data": {"id_rol": 2, "email": "operator@test"}}) as remote:
            token = exchange_session(self.tenant.id, "real-upstream-token")
            actor = exam_user("Bearer " + token, self.tenant)
            self.assertEqual(actor["role"], 2)
            remote.assert_called_once_with("/api/user", token="real-upstream-token")
            with self.assertRaises(HTTPException):
                exam_admin(actor)

    def test_network_permission_error_has_actionable_message(self):
        import urllib.error
        with patch("app.exam_auth.urllib.request.urlopen", side_effect=urllib.error.URLError(PermissionError("blocked"))):
            with self.assertRaises(HTTPException) as error:
                remote_json("/api/login", form={"email": "test", "password": "test"})
            self.assertEqual(error.exception.status_code, 503)
            self.assertIn("Reiniciar-Servidor.cmd", error.exception.detail)

    def test_rate_limit_returns_retry_after_to_client(self):
        from types import SimpleNamespace
        from app.security import _check_rate_limit
        from app.main import http_exception_handler
        redis = SimpleNamespace(incr=lambda key: 101, ttl=lambda key: 23)
        with patch("app.security._get_redis", return_value=redis):
            with self.assertRaises(HTTPException) as error:
                _check_rate_limit(self.tenant, SimpleNamespace(url=SimpleNamespace(path="/v2/enroll"), headers={}, method="POST"))
        self.assertEqual(error.exception.headers["Retry-After"], "23")
        response = asyncio.run(http_exception_handler(None, error.exception))
        self.assertEqual(response.status_code, 429)
        self.assertEqual(response.headers["retry-after"], "23")

    def test_mass_import_bypasses_rate_only_for_verified_admin(self):
        from types import SimpleNamespace
        from app.security import _check_rate_limit
        def request(token, path="/v2/enroll", root_path=""):
            return SimpleNamespace(url=SimpleNamespace(path=root_path + path), method="POST", scope={"root_path": root_path},
                headers={"X-Biometric-Import": "1", "Authorization": "Bearer " + token})
        with patch("app.exam_auth._get_redis", return_value=self.redis), patch(
            "app.security._get_redis", side_effect=AssertionError("El importador autorizado no debe consumir el límite normal")):
            admin = create_session(self.tenant.id, {"status": True, "token": "upstream", "data": {"id_rol": 1}})
            operator = create_session(self.tenant.id, {"status": True, "token": "upstream", "data": {"id_rol": 2}})
            _check_rate_limit(self.tenant, request(admin))
            _check_rate_limit(self.tenant, request(admin, root_path="/biometrico/huellas"))
            with self.assertRaises(HTTPException) as error:
                _check_rate_limit(self.tenant, request(operator))
            self.assertEqual(error.exception.status_code, 403)
            with self.assertRaises(HTTPException):
                _check_rate_limit(self.tenant, request("forged"))
            with self.assertRaises(HTTPException):
                _check_rate_limit(self.tenant, request(admin, "/v2/admin/tenants"))

    def preview(self, rows):
        return preview(self.p.id, UploadFile(file=io.BytesIO(workbook(rows)), filename="distribucion.xlsx"), self.actor, self.db)

    def test_excel_name_mismatch_and_duplicate_rejected(self):
        with patch("app.exam_api._get_redis", return_value=self.redis):
            result = self.preview([["01234567", "Persona Equivocada", "B", "203", "Medicina"]])
            self.assertEqual(result["errores"], 1)
            result = self.preview([["01234567", "Ana Perez", "B", "203", "Medicina"],
                                   ["1234567", "Ana Perez", "B", "203", "Medicina"]])
            self.assertEqual(result["validos"], 0)

    def test_excel_preview_then_explicit_commit_preserves_dni(self):
        with patch("app.exam_api._get_redis", return_value=self.redis):
            result = self.preview([["01234567", "PEREZ ANA", "B", "203", "Medicina"]])
            self.assertEqual(result["validos"], 1)
            self.assertEqual(self.db.query(ExamAssignment).count(), 0)
            commit_distribution(self.p.id, CommitImport(preview_id=result["preview_id"]), self.actor, self.db)
            self.assertEqual(self.db.query(ExamAssignment).one().aula, "203")
            self.assertEqual(self.person.documento, "01234567")

    def test_excel_wrong_file_rejected(self):
        with self.assertRaises(HTTPException):
            read_xlsx(b"not an excel file")

    def test_http_requires_session_and_admin_role(self):
        from app.main import app
        from app.security import get_tenant
        from app.db import get_db
        app.dependency_overrides[get_tenant] = lambda: self.tenant
        app.dependency_overrides[get_db] = lambda: self.db

        async def get(path, token=""):
            sent = []
            async def receive():
                return {"type": "http.request", "body": b"", "more_body": False}
            async def send(message):
                sent.append(message)
            scope = {"type": "http", "asgi": {"version": "3.0", "spec_version": "2.4"},
                     "http_version": "1.1", "method": "GET", "scheme": "http", "path": path,
                     "raw_path": path.encode(), "query_string": b"", "root_path": "",
                     "headers": [(b"authorization", ("Bearer " + token).encode())] if token else [],
                     "client": ("127.0.0.1", 1234), "server": ("test", 80)}
            await app(scope, receive, send)
            return next(m["status"] for m in sent if m["type"] == "http.response.start")
        try:
            with patch("app.exam_auth._get_redis", return_value=self.redis):
                self.assertEqual(asyncio.run(get("/v2/exam/template")), 401)
                token = create_session(self.tenant.id, {"status": True, "token": "remote", "data": {"id_rol": 2}})
                self.assertEqual(asyncio.run(get("/v2/exam/template", token)), 403)
                self.assertEqual(asyncio.run(get(f"/v2/exam/{self.p.id}/candidate/{self.person.documento}", token)), 409)
        finally:
            app.dependency_overrides.clear()


if __name__ == "__main__":
    unittest.main()
