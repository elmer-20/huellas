"""Caché Redis para plantillas de procesos activos.

Almacena las plantillas de un proceso en Redis para evitar consultas
repetidas a PostgreSQL durante verificación 1:N.
"""

import json
import logging

import redis

from ..config import settings

logger = logging.getLogger(__name__)

_redis: redis.Redis | None = None


def _get_redis() -> redis.Redis:
    """Crea el cliente Redis perezosamente (una sola vez, bajo demanda)."""
    global _redis
    if _redis is None:
        _redis = redis.from_url(settings.REDIS_URL, decode_responses=True, protocol=2)
    return _redis


def _process_key(tenant_id: int, process_id: int) -> str:
    return f"proc:{tenant_id}:{process_id}"


def preload_process(db, tenant_id: int, process_id: int, ttl: int = 3600) -> int:
    """
    Precarga las plantillas de un proceso en Redis.
    Devuelve la cantidad de plantillas cargadas.
    """
    from ..models import Huella, Inscripcion, Persona

    rows = (
        db.query(Huella, Persona)
        .join(Inscripcion, Huella.inscripcion_id == Inscripcion.id)
        .join(Persona, Huella.persona_id == Persona.id)
        .filter(
            Huella.inquilino_id == tenant_id,
            Huella.proceso_id == process_id,
            Huella.es_referencia.is_(True),
        )
        .all()
    )

    pipe = _get_redis().pipeline()
    key = _process_key(tenant_id, process_id)
    pipe.delete(key)

    for huella, persona in rows:
        entry = {
            "persona_id": persona.id,
            "documento": persona.documento,
            "nombres": persona.nombres,
            "apellidos": persona.apellidos,
            "metadatos": persona.metadatos,
            "plantilla_b64": huella.plantilla_b64,
            "firma": huella.firma,
            "mano": huella.mano,
            "etapa": huella.etapa,
        }
        field = f"{persona.id}:{huella.mano}:{huella.dedo}"
        pipe.hset(key, field, json.dumps(entry))

    if ttl > 0:
        pipe.expire(key, ttl)
    pipe.execute()

    count = len(rows)
    logger.info("Caché Redis precargado: proceso %d, %d plantillas", process_id, count)
    return count


def get_process_templates(tenant_id: int, process_id: int) -> list[dict]:
    """Lee las plantillas cacheadas de un proceso desde Redis."""
    key = _process_key(tenant_id, process_id)
    raw = _get_redis().hgetall(key)
    if not raw:
        return []
    return [json.loads(v) for v in raw.values()]


def clear_process_cache(tenant_id: int, process_id: int) -> None:
    """Elimina el caché de un proceso."""
    _get_redis().delete(_process_key(tenant_id, process_id))
    logger.info("Caché Redis eliminado: proceso %d", process_id)


def is_process_cached(tenant_id: int, process_id: int) -> bool:
    """Verifica si un proceso ya está cacheado."""
    return _get_redis().exists(_process_key(tenant_id, process_id)) > 0
