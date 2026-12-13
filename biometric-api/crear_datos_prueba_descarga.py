"""Crea un proceso y un postulante ficticios para probar la descarga offline local."""
import base64
import hashlib
import io
import math

from PIL import Image, ImageDraw, ImageFilter
from sqlalchemy.engine import make_url

from app.config import settings
from app.db import SessionLocal
from app.exam_models import AdmissionStatus, ExamAssignment
from app.models import Huella, Inquilino, Inscripcion, Persona, Proceso
from app.services.capture_storage import save_image
from app.services.fingerprint import compute_signature, extract_template


PROCESS_CODE = "PRUEBA-LOCAL-DESCARGA"
PROCESS_NAME = "PRUEBA LOCAL - DESCARGA OFFLINE"
TEST_NAME = "POSTULANTE FICTICIO DE PRUEBA"


def png_photo():
    image = Image.new("RGB", (320, 400), (226, 232, 238))
    draw = ImageDraw.Draw(image)
    draw.ellipse((104, 54, 216, 166), fill=(118, 135, 150))
    draw.rounded_rectangle((65, 170, 255, 390), radius=82, fill=(118, 135, 150))
    output = io.BytesIO()
    image.save(output, format="PNG")
    return output.getvalue()


def png_fingerprint():
    width = height = 512
    image = Image.new("L", (width, height), 255)
    pixels = image.load()
    for y in range(height):
        for x in range(width):
            dx, dy = x - width / 2, y - height / 2
            radius = math.hypot(dx, dy)
            angle = math.atan2(dy, dx)
            phase = radius + 14 * math.sin(angle * 1.7) + 4 * math.sin(angle * 3.1)
            pixels[x, y] = max(0, min(255, int(128 + 95 * math.cos(phase * math.pi / 7)
                                           + 3 * math.sin(x * .21 + y * .13))))
    image = image.filter(ImageFilter.GaussianBlur(.55))
    output = io.BytesIO()
    image.save(output, format="PNG")
    return output.getvalue()


def main():
    url = make_url(settings.DATABASE_URL)
    if (url.get_backend_name() != "mysql" or url.host not in ("localhost", "127.0.0.1", "::1")
            or url.database not in ("biometric", "biometric_dev")):
        raise SystemExit("Protección: este generador solo permite MySQL local 'biometric' o 'biometric_dev'.")
    if not settings.BIOMETRIC_DESKTOP_API_KEY:
        raise SystemExit("Configure BIOMETRIC_DESKTOP_API_KEY en .env antes de crear los datos locales.")

    tenant_hash = hashlib.sha256(settings.BIOMETRIC_DESKTOP_API_KEY.encode()).hexdigest()
    photo = base64.b64encode(png_photo()).decode("ascii")
    fingerprint = png_fingerprint()
    template = extract_template(fingerprint, 500)
    signature = compute_signature(template)

    with SessionLocal.begin() as db:
        tenant = db.query(Inquilino).filter_by(clave_api_hash=tenant_hash, activo=True).one_or_none()
        if tenant is None:
            raise SystemExit("No se encontró la institución local vinculada a la clave del escritorio.")
        process = db.query(Proceso).filter_by(inquilino_id=tenant.id, codigo=PROCESS_CODE).one_or_none()
        if process is None:
            process = Proceso(inquilino_id=tenant.id, codigo=PROCESS_CODE,
                              nombre=PROCESS_NAME, estado="activo", ttl_cache=3600)
            db.add(process)
            db.flush()

        assignment = db.query(ExamAssignment).filter_by(inquilino_id=tenant.id,
            proceso_id=process.id).order_by(ExamAssignment.id).first()
        if assignment:
            person = db.query(Persona).filter_by(id=assignment.persona_id, inquilino_id=tenant.id).one()
        else:
            used = {row[0] for row in db.query(Persona.documento).filter_by(inquilino_id=tenant.id)
                    .filter(Persona.documento.like("99999%"))}
            dni = next((f"{number:08d}" for number in range(99999999, 99999000, -1)
                        if f"{number:08d}" not in used), None)
            if dni is None:
                raise SystemExit("No hay DNI ficticio disponible en el rango reservado 99999xxx.")
            person = Persona(inquilino_id=tenant.id, documento=dni,
                             nombres="POSTULANTE FICTICIO", apellidos="PRUEBA LOCAL")
            db.add(person)
            db.flush()
            enrollment = Inscripcion(inquilino_id=tenant.id, persona_id=person.id,
                                     proceso_id=process.id, estado="validado", etapa="Inscripción")
            db.add(enrollment)
            db.flush()
            db.add(AdmissionStatus(inquilino_id=tenant.id, proceso_id=process.id,
                                   documento=dni, nombre=TEST_NAME, estado="INSCRITO",
                                   programa="PROGRAMA DE PRUEBA"))
            assignment = ExamAssignment(inquilino_id=tenant.id, proceso_id=process.id,
                persona_id=person.id, nombres=TEST_NAME, pabellon="PABELLÓN DE PRUEBA",
                aula="AULA 01", programa="PROGRAMA DE PRUEBA", foto_b64=photo,
                lote="prueba-local", cargado_por="generador-local")
            db.add(assignment)
            db.flush()

        status = db.get(AdmissionStatus, (tenant.id, process.id, person.documento))
        if status is None:
            db.add(AdmissionStatus(inquilino_id=tenant.id, proceso_id=process.id,
                documento=person.documento, nombre=TEST_NAME, estado="INSCRITO",
                programa="PROGRAMA DE PRUEBA"))
        elif status.estado.upper() != "INSCRITO":
            status.estado = "INSCRITO"

        if assignment.foto_b64 is None:
            assignment.foto_b64 = photo

        existing = db.query(Huella).filter_by(inquilino_id=tenant.id,
            persona_id=person.id, proceso_id=process.id).first()
        if existing is None:
            enrollment = db.query(Inscripcion).filter_by(inquilino_id=tenant.id,
                persona_id=person.id, proceso_id=process.id).one()
            row = Huella(inquilino_id=tenant.id, persona_id=person.id,
                inscripcion_id=enrollment.id, proceso_id=process.id,
                mano="derecha", dedo="indice", etapa="Inscripción",
                plantilla_b64=template, firma=signature, es_referencia=True,
                estado_consistencia="consistente")
            db.add(row)
            db.flush()
            row.imagen_path = save_image(fingerprint, tenant.id, person.id, row.id)

        print(f"Proceso: {process.codigo} — {process.nombre}")
        print(f"Postulante ficticio: DNI {person.documento}")
        print("Incluye una foto sintética y una imagen/plantilla de huella sintética.")
        print("Cree un operador local activo en Preparación de examen y descargue este proceso.")


if __name__ == "__main__":
    main()
