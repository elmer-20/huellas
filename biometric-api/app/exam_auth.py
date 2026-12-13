"""Sesiones del examen emitidas tras autenticar contra Admisión (sin roles del cliente)."""
import hashlib
import json
import secrets
import urllib.error
import urllib.request

from fastapi import Depends, Header, HTTPException

from .security import _get_redis, get_tenant
from .config import settings

ADMISION = "https://inscripciones.admision.unap.edu.pe"


def remote_json(path, token=None, form=None, payload=None):
    headers = {"Accept": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    data = None
    if form is not None:
        boundary = secrets.token_hex(24)
        parts = [f'--{boundary}\r\nContent-Disposition: form-data; name="{key}"\r\n\r\n{value}\r\n'
                 for key, value in form.items()]
        data = ("".join(parts) + f"--{boundary}--\r\n").encode("utf-8")
        headers["Content-Type"] = f"multipart/form-data; boundary={boundary}"
    elif payload is not None:
        data = json.dumps(payload).encode()
        headers["Content-Type"] = "application/json"
    request = urllib.request.Request(ADMISION + path, data=data, headers=headers)
    try:
        with urllib.request.urlopen(request, timeout=20) as response:
            return json.load(response)
    except urllib.error.HTTPError as exc:
        if path == "/api/login":
            messages = {
                401: "Admisión no pudo iniciar sesión con ese correo y contraseña.",
                403: "Admisión denegó el inicio de sesión para esta cuenta.",
                422: "Admisión no aceptó los datos de inicio de sesión. Verifique el correo registrado y la contraseña.",
            }
            if exc.code in messages:
                raise HTTPException(exc.code, messages[exc.code]) from exc
        if exc.code == 404:
            raise HTTPException(404, "La ruta consultada no existe en Admisión.") from exc
        raise HTTPException(401 if exc.code in (401, 403, 422) else 502,
                            "Admisión rechazó las credenciales o el acceso." if exc.code in (401, 403, 422)
                            else "Admisión no está disponible.") from exc
    except (OSError, ValueError) as exc:
        reason = getattr(exc, "reason", exc)
        if isinstance(reason, PermissionError):
            raise HTTPException(503, "Python no tiene permiso de red para consultar Admisión. Ejecute Reiniciar-Servidor.cmd desde Windows y vuelva a iniciar sesión.") from exc
        raise HTTPException(503, "El servidor no pudo conectarse a Admisión. Revise la conexión del servidor, no el rol del usuario.") from exc


def exchange_session(tenant_id, upstream_token, *, desktop=False):
    if not upstream_token:
        raise HTTPException(401, "Inicie sesión nuevamente.")
    try:
        profile = remote_json(settings.ADMISION_USER_PATH, token=upstream_token)
    except HTTPException as exc:
        if exc.status_code == 404:
            raise HTTPException(409, "Admisión no permite renovar esta sesión. Cierre la aplicación e inicie sesión nuevamente con el servidor activo.") from exc
        raise
    if profile.get("status") is False:
        raise HTTPException(401, "La sesión de Admisión ya no es válida.")
    data = profile.get("data", profile)
    if not isinstance(data, dict):
        raise HTTPException(401, "No se pudo revalidar la cuenta en Admisión. Inicie sesión nuevamente.")
    return create_session(tenant_id, {"status": True, "token": upstream_token, "data": data}, desktop=desktop)


def session_key(token):
    return "exam:session:" + hashlib.sha256(token.encode()).hexdigest()


def create_session(tenant_id, response, *, desktop=False):
    data = response.get("data", {})
    try:
        role = int(data.get("id_rol", 0))
    except (TypeError, ValueError):
        role = 0
    if response.get("status") is not True or not response.get("token") or role not in (1, 2):
        raise HTTPException(403, "Su cuenta no tiene acceso al sistema de asistencia.")
    token = secrets.token_urlsafe(32)
    actor = {"tenant_id": tenant_id, "role": role, "email": str(data.get("email", "")),
             "name": str(data.get("name", "")), "remote_token": response["token"], "desktop": desktop}
    _get_redis().setex(session_key(token), 12 * 3600, json.dumps(actor))
    return token


def read_session(token, tenant_id=None):
    raw = _get_redis().get(session_key(token))
    if not raw:
        raise HTTPException(401, "La sesión de examen expiró. Inicie sesión nuevamente.")
    actor = json.loads(raw)
    if tenant_id is not None and actor["tenant_id"] != tenant_id:
        raise HTTPException(403, "La sesión pertenece a otra institución.")
    return actor


def exam_user(authorization: str = Header(""), tenant=Depends(get_tenant)):
    if not authorization.startswith("Bearer "):
        raise HTTPException(401, "Inicie sesión nuevamente.")
    return read_session(authorization[7:], tenant.id)


def exam_admin(actor=Depends(exam_user)):
    if actor["role"] != 1:
        raise HTTPException(403, "Solo el administrador puede cargar la distribución de aulas.")
    return actor
