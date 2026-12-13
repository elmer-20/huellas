"""Seguridad: hash de API key, dependencia get_tenant, rate limit y validación de archivo."""

import hashlib
import hmac
import logging
import re

import redis
from fastapi import Depends, Header, HTTPException, Request
from sqlalchemy.orm import Session

from .config import get_tenant_config, settings
from .db import get_db
from .models import Inquilino

logger = logging.getLogger(__name__)

_redis: redis.Redis | None = None


def _get_redis() -> redis.Redis:
    """Crea el cliente Redis perezosamente (una sola vez, bajo demanda)."""
    global _redis
    if _redis is None:
        _redis = redis.from_url(settings.REDIS_URL, decode_responses=True, protocol=2)
    return _redis


# ─── API key ─────────────────────────────────────────────────────────────────

def hash_api_key(raw: str) -> str:
    """Hashea una API key con SHA-256 (determinístico, para lookup O(1))."""
    return hashlib.sha256(raw.encode()).hexdigest()


def verify_api_key(raw: str, hashed: str) -> bool:
    """Verifica una API key contra su hash SHA-256."""
    return hmac.compare_digest(hash_api_key(raw), hashed)


def get_admin(x_admin_key: str = Header(..., alias="X-Admin-Key")) -> None:
    """Dependencia de administración. Valida X-Admin-Key contra settings.ADMIN_API_KEY.

    Las rutas /v2/admin/* la usan para crear tenants y procesos.
    """
    if not hmac.compare_digest(x_admin_key, settings.ADMIN_API_KEY):
        raise HTTPException(status_code=401, detail="Admin key inválida")


def get_tenant(
    request: Request,
    x_api_key: str | None = Header(None, alias="X-API-Key"),
    db: Session = Depends(get_db),
) -> Inquilino:
    """
    Dependencia principal de autenticación.
    Resuelve el inquilino desde la API key y aplica rate limit.
    """
    if x_api_key:
        tenant = _resolve_tenant(db, x_api_key)
    else:
        from .exam_auth import read_session
        token = request.headers.get("X-Desktop-Session")
        if not token:
            raise HTTPException(401, "Inicie sesión en la aplicación de escritorio.")
        actor = read_session(token, settings.PORTAL_TENANT_ID)
        if not settings.PORTAL_TENANT_ID or not actor.get("desktop"):
            raise HTTPException(403, "La sesión no corresponde al escritorio.")
        path = request.url.path.removeprefix(request.scope.get("root_path", ""))
        if not desktop_route_allowed(request.method, path, actor["role"]):
            raise HTTPException(403, "Su cuenta no tiene permiso para esta operación.")
        tenant = db.get(Inquilino, actor["tenant_id"])
        if tenant and not tenant.activo:
            tenant = None
    if tenant is None:
        raise HTTPException(status_code=401, detail="API key inválida o inactiva")
    _check_rate_limit(tenant, request)
    return tenant


def desktop_route_allowed(method: str, path: str, role: int) -> bool:
    if path.startswith(("/v2/exam/", "/v2/exam-transfer/")):
        return role in (1, 2)
    if method == "GET" and path == "/v2/tenant/config":
        return role in (1, 2)
    if path in ("/v2/tenant/config", "/v2/auditoria") or method == "DELETE":
        return role == 1 and bool(re.fullmatch(
            r"/v2/(tenant/config|auditoria|huellas/\d+)", path))
    if method == "GET":
        return role in (1, 2) and bool(re.fullmatch(
            r"/v2/(sync|processes|processes/\d+/postulantes|persons(?:/\d+)?|huellas(?:/\d+/imagen)?)", path))
    if method == "PUT":
        return role == 1 and bool(re.fullmatch(r"/v2/(processes|persons)/\d+", path))
    if method == "POST":
        common = ("/v2/enroll", "/v2/sync/enrollments", "/v2/validate-fingerprint",
                  "/v2/verify-1n", "/v2/verify-11", "/v2/compare-images", "/v2/identify-with-history")
        return ((role in (1, 2) and (path in common or bool(re.fullmatch(r"/v2/persons/\d+/compare-huellas", path))))
                or (role == 1 and bool(re.fullmatch(r"/v2/(processes|huellas/\d+/resolver|persons/\d+/observar)", path))))
    return False


def _resolve_tenant(db: Session, api_key: str) -> Inquilino | None:
    """Busca el inquilino por hash de API key en una query indexada O(1)."""
    h = hash_api_key(api_key)
    return db.query(Inquilino).filter(
        Inquilino.clave_api_hash == h,
        Inquilino.activo.is_(True),
    ).first()


# ─── Rate limiting ───────────────────────────────────────────────────────────

def _check_rate_limit(tenant: Inquilino, request: Request) -> None:
    """Rate limit por inquilino + endpoint usando Redis."""
    if request.headers.get("X-Biometric-Import") == "1":
        # Solo la sesión de un administrador real habilita el flujo masivo.
        # El cliente no puede declarar un rol para omitir el límite.
        from .exam_auth import read_session
        authorization = request.headers.get("Authorization", "")
        if not authorization.startswith("Bearer "):
            raise HTTPException(401, "La importación masiva requiere iniciar sesión como administrador.")
        actor = read_session(authorization[7:], tenant.id)
        if actor["role"] != 1:
            raise HTTPException(403, "Solo el administrador puede realizar importaciones masivas.")
        path = request.url.path.removeprefix(request.scope.get("root_path", ""))
        allowed = (request.method == "POST" and path == "/v2/enroll") or (
            request.method == "GET" and (path in ("/v2/processes", "/v2/persons") or re.fullmatch(r"/v2/persons/[0-9]+", path)))
        if not allowed:
            raise HTTPException(403, "Esta ruta no admite el modo de importación.")
        return
    cfg = get_tenant_config(tenant)
    limite = cfg["limite_tasa"]
    endpoint = request.url.path
    key = f"rate:{tenant.id}:{endpoint}"
    r = _get_redis()
    current = r.incr(key)
    if current == 1:
        r.expire(key, settings.RATE_LIMIT_WINDOW)
    if current > limite:
        remaining = r.ttl(key)
        raise HTTPException(
            status_code=429,
            detail=f"Límite de tasa excedido ({limite} requests por {settings.RATE_LIMIT_WINDOW}s en {endpoint})",
            headers={"Retry-After": str(remaining if remaining > 0 else settings.RATE_LIMIT_WINDOW)},
        )


# ─── Validación de archivo ──────────────────────────────────────────────────

_MAGIC_BYTES = {
    b"\xff\xd8\xff": "image/jpeg",
    b"\x89PNG": "image/png",
    b"BM": "image/bmp",
    b"RIFF": "image/webp",  # RIFF....WEBP
}


def _detect_mime(data: bytes) -> str:
    for magic, mime in _MAGIC_BYTES.items():
        if data.startswith(magic):
            if mime == "image/webp" and data[8:12] != b"WEBP":
                return "application/octet-stream"
            return mime
    return "application/octet-stream"


def validate_file(tenant: Inquilino, image_bytes: bytes) -> None:
    """Valida tipo MIME y tamaño del archivo contra la configuración del inquilino."""
    cfg = get_tenant_config(tenant)
    max_bytes = cfg["max_mb_archivo"] * 1024 * 1024
    if len(image_bytes) > max_bytes:
        raise HTTPException(
            status_code=413,
            detail=f"El archivo excede el tamaño máximo de {cfg['max_mb_archivo']}MB",
        )
    detected = _detect_mime(image_bytes)
    if detected not in cfg["mimes_permitidos"]:
        raise HTTPException(
            status_code=415,
            detail=f"Tipo de archivo no permitido: {detected}. Permitidos: {', '.join(cfg['mimes_permitidos'])}",
        )
