"""Matcher: verificación 1:1, 1:N y búsqueda en histórico.

Usa pre-filtrado por firma para reducir candidatos antes del match fino
de SourceAFIS.
"""

import logging

from sqlalchemy.orm import Session

from ..config import settings
from ..models import Huella, HuellaReferencia, Inquilino, Persona
from . import cache
from .fingerprint import (
    compute_signature,
    identify,
    identify_all,
    signature_distance,
    verify_templates_with_threshold,
)

logger = logging.getLogger(__name__)


def verify_1_1(
    db: Session,
    tenant_id: int,
    persona_id: int,
    probe_b64: str,
    mano: str,
    threshold: float,
) -> dict:
    """Verificación 1:1 contra la huella de referencia de una persona/mano."""
    ref = (
        db.query(HuellaReferencia)
        .filter(
            HuellaReferencia.inquilino_id == tenant_id,
            HuellaReferencia.persona_id == persona_id,
            HuellaReferencia.mano == mano,
        )
        .first()
    )

    if not ref:
        # Fallback: buscar cualquier huella de la persona con esa mano
        huella = (
            db.query(Huella)
            .filter(
                Huella.inquilino_id == tenant_id,
                Huella.persona_id == persona_id,
                Huella.mano == mano,
            )
            .order_by(Huella.fecha_creacion.desc())
            .first()
        )
        if not huella:
            return {"matched": False, "score": 0.0}
        result = verify_templates_with_threshold(probe_b64, huella.plantilla_b64, threshold)
        return result

    return verify_templates_with_threshold(probe_b64, ref.plantilla_b64, threshold)


def verify_1_n(
    db: Session,
    tenant_id: int,
    probe_b64: str,
    threshold: float,
    process_id: int | None = None,
    alcance: str = "proceso",
    mano: str | None = None,
    etapa: str | None = None,
    incluir_observadas: bool = False,
) -> dict:
    """
    Verificación 1:N con alcance configurable.

    - alcance=proceso: usa caché Redis del proceso (precarga automática si no existe).
    - alcance=global: busca en todas las huellas de referencia del tenant.

    Aplica pre-filtro por firma antes del match fino.
    """
    probe_sig = compute_signature(probe_b64)

    if alcance == "proceso" and process_id:
        candidates = _get_process_candidates(tenant_id, process_id, db, mano=mano, etapa=etapa, incluir_observadas=incluir_observadas)
    else:
        candidates = _get_global_candidates(db, tenant_id, mano=mano, etapa=etapa, incluir_observadas=incluir_observadas)

    if not candidates:
        return {"matched": False, "persona_id": None, "score": 0.0, "candidatos": []}

    # Pre-filtrado por firma
    candidates = _prefilter(probe_sig, candidates)

    logger.info("verify_1_n: %d candidatos tras pre-filtro (alcance=%s)", len(candidates), alcance)

    # Match fino — ns="p" evita colisión con search_history que usa ns="h"
    afis_candidates = [
        {
            "id": c["persona_id"],
            "nombre": c.get("documento", ""),
            "template": c["plantilla_b64"],
            "mano": c["mano"],
            "ns": "p",
            "meta": c,
        }
        for c in candidates
    ]

    match = identify(probe_b64, afis_candidates, threshold=threshold)

    if match and match["score"] >= threshold:
        meta = match.get("meta", {})
        return {
            "matched": True,
            "persona_id": match["id"],
            "score": match["score"],
            "candidatos": [
                {
                    "persona_id": match["id"],
                    "documento": meta.get("documento"),
                    "nombres": meta.get("nombres"),
                    "apellidos": meta.get("apellidos"),
                    "metadatos": meta.get("metadatos"),
                    "score": match["score"],
                }
            ],
        }

    return {"matched": False, "persona_id": None, "score": 0.0, "candidatos": []}


def verify_1_n_admin(
    db: Session,
    probe_b64: str,
    threshold: float,
    inquilino_id: int | None = None,
    mano: str | None = None,
    etapa: str | None = None,
) -> dict:
    """Verificación 1:N global a través de TODOS los tenants (solo admin).
    Filtros opcionales: inquilino_id, mano, etapa. Requiere X-Admin-Key."""
    probe_sig = compute_signature(probe_b64)

    q = (
        db.query(Huella, Persona, Inquilino)
        .join(Persona, Huella.persona_id == Persona.id)
        .join(Inquilino, Huella.inquilino_id == Inquilino.id)
        .filter(Huella.es_referencia.is_(True))
    )
    if inquilino_id:
        q = q.filter(Huella.inquilino_id == inquilino_id)
    if mano:
        q = q.filter(Huella.mano == mano)
    if etapa:
        q = q.filter(Huella.etapa == etapa)

    rows = q.all()
    if not rows:
        return {"matched": False, "persona_id": None, "score": 0.0, "candidatos": []}

    candidates = [
        {
            "persona_id": p.id,
            "documento": p.documento,
            "nombres": p.nombres,
            "apellidos": p.apellidos,
            "metadatos": p.metadatos,
            "plantilla_b64": h.plantilla_b64,
            "firma": h.firma,
            "mano": h.mano,
            "etapa": h.etapa,
            "inquilino_id": t.id,
            "inquilino_nombre": t.nombre,
        }
        for h, p, t in rows
    ]

    candidates = _prefilter(probe_sig, candidates)
    logger.info("verify_1_n_admin: %d candidatos tras pre-filtro", len(candidates))

    afis_candidates = [
        {
            "id": c["persona_id"],
            "nombre": c.get("documento", ""),
            "template": c["plantilla_b64"],
            "mano": c["mano"],
            "ns": "p",
            "meta": c,
        }
        for c in candidates
    ]

    match = identify(probe_b64, afis_candidates, threshold=threshold)
    if match and match["score"] >= threshold:
        meta = match.get("meta", {})
        return {
            "matched": True,
            "persona_id": match["id"],
            "score": match["score"],
            "candidatos": [
                {
                    "persona_id": match["id"],
                    "documento": meta.get("documento"),
                    "nombres": meta.get("nombres"),
                    "apellidos": meta.get("apellidos"),
                    "metadatos": meta.get("metadatos"),
                    "score": match["score"],
                    "inquilino_id": meta.get("inquilino_id"),
                    "inquilino_nombre": meta.get("inquilino_nombre"),
                }
            ],
        }

    return {"matched": False, "persona_id": None, "score": 0.0, "candidatos": []}


def search_history(
    db: Session,
    tenant_id: int,
    probe_b64: str,
    threshold: float,
    mano: str | None = None,
    etapa: str | None = None,
    incluir_observadas: bool = False,
) -> list[dict]:
    """
    Búsqueda en el histórico global de huellas (tabla huellas).
    Devuelve TODAS las coincidencias >= threshold.
    """
    probe_sig = compute_signature(probe_b64)

    q = (
        db.query(Huella, Persona)
        .join(Persona, Huella.persona_id == Persona.id)
        .filter(Huella.inquilino_id == tenant_id)
    )
    if not incluir_observadas:
        q = q.filter(Huella.estado_consistencia != "observado")
    if mano:
        q = q.filter(Huella.mano == mano)
    if etapa:
        q = q.filter(Huella.etapa == etapa)
    huellas = q.all()

    if not huellas:
        return []

    candidates = []
    for h, p in huellas:
        candidates.append({
            "huella_id": h.id,
            "persona_id": p.id,
            "documento": p.documento,
            "nombres": p.nombres,
            "apellidos": p.apellidos,
            "metadatos": p.metadatos,
            "plantilla_b64": h.plantilla_b64,
            "firma": h.firma,
            "mano": h.mano,
            "etapa": h.etapa,
            "proceso_id": h.proceso_id,
            "fecha_creacion": h.fecha_creacion,
        })

    # Pre-filtrado por firma
    candidates = _prefilter(probe_sig, candidates)

    logger.info("search_history: %d candidatos tras pre-filtro", len(candidates))

    # Usar huella_id como identificador único para el caché de SourceAFIS
    # (una persona puede tener múltiples huellas en el histórico)
    afis_candidates = [
        {
            "id": c["huella_id"],
            "nombre": c.get("documento", ""),
            "template": c["plantilla_b64"],
            "mano": c["mano"],
            "ns": "h",
            "meta": c,
        }
        for c in candidates
    ]

    matches = identify_all(probe_b64, afis_candidates, threshold=threshold)

    result = []
    for m in matches:
        meta = m.get("meta", {})
        result.append({
            "persona_id": meta.get("persona_id"),
            "documento": meta.get("documento"),
            "nombres": meta.get("nombres"),
            "apellidos": meta.get("apellidos"),
            "metadatos": meta.get("metadatos"),
            "huella_id": meta.get("huella_id"),
            "mano": meta.get("mano"),
            "etapa": meta.get("etapa"),
            "proceso_id": meta.get("proceso_id"),
            "fecha_creacion": meta.get("fecha_creacion"),
            "score": m["score"],
        })

    result.sort(key=lambda x: x["score"], reverse=True)
    return result


# ─── Helpers ─────────────────────────────────────────────────────────────────

def _prefilter(probe_sig: str, candidates: list[dict]) -> list[dict]:
    """Pre-filtrado por firma: conserva el % más similar (mínimo N)."""
    with_sig = [c for c in candidates if c.get("firma")]
    without_sig = [c for c in candidates if not c.get("firma")]

    if not with_sig:
        return candidates

    scored = [(signature_distance(probe_sig, c["firma"]), c) for c in with_sig]
    scored.sort(key=lambda x: x[0])

    keep = max(settings.SIGNATURE_PREFILTER_MIN, int(len(with_sig) * settings.SIGNATURE_PREFILTER_RATIO))
    kept = [c for _, c in scored[:keep]]

    logger.info(
        "Pre-filtro firma: %d → %d candidatos (keep=%d, top_dist=%.4f)",
        len(with_sig), len(kept), keep, scored[0][0] if scored else 0,
    )

    return kept + without_sig


def _get_process_candidates(
    tenant_id: int, process_id: int, db: Session,
    mano: str | None = None, etapa: str | None = None,
    incluir_observadas: bool = False,
) -> list[dict]:
    """Obtiene candidatos del proceso desde Redis (precarga si es necesario). Si incluir_observadas, agrega huellas observadas del proceso desde PG."""
    if not cache.is_process_cached(tenant_id, process_id):
        from ..models import Proceso

        proceso = db.query(Proceso).filter(Proceso.id == process_id).first()
        ttl = proceso.ttl_cache if proceso else 3600
        cache.preload_process(db, tenant_id, process_id, ttl)

    candidates = cache.get_process_templates(tenant_id, process_id)
    if incluir_observadas:
        # Agregar observadas del proceso que no están en caché (es_referencia=false)
        obs = db.query(Huella, Persona).join(Persona, Huella.persona_id == Persona.id).filter(
            Huella.inquilino_id == tenant_id, Huella.proceso_id == process_id, Huella.estado_consistencia == "observado"
        ).all()
        for h, p in obs:
            candidates.append({
                "persona_id": p.id, "documento": p.documento, "nombres": p.nombres, "apellidos": p.apellidos, "metadatos": p.metadatos,
                "plantilla_b64": h.plantilla_b64, "firma": h.firma, "mano": h.mano, "etapa": h.etapa,
            })
    if mano:
        candidates = [c for c in candidates if c.get("mano") == mano]
    if etapa:
        candidates = [c for c in candidates if c.get("etapa") == etapa]
    return candidates


def _get_global_candidates(
    db: Session, tenant_id: int,
    mano: str | None = None, etapa: str | None = None,
    incluir_observadas: bool = False,
) -> list[dict]:
    """Obtiene las huellas de referencia del tenant. Si incluir_observadas, agrega también las observadas."""
    q = (
        db.query(Huella, Persona)
        .join(Persona, Huella.persona_id == Persona.id)
        .filter(Huella.inquilino_id == tenant_id, Huella.es_referencia.is_(True))
    )
    if mano:
        q = q.filter(Huella.mano == mano)
    if etapa:
        q = q.filter(Huella.etapa == etapa)
    rows = q.all()
    result = [
        {
            "persona_id": p.id, "documento": p.documento, "nombres": p.nombres, "apellidos": p.apellidos, "metadatos": p.metadatos,
            "plantilla_b64": h.plantilla_b64, "firma": h.firma, "mano": h.mano, "etapa": h.etapa,
        }
        for h, p in rows
    ]
    if incluir_observadas:
        q2 = db.query(Huella, Persona).join(Persona, Huella.persona_id == Persona.id).filter(
            Huella.inquilino_id == tenant_id, Huella.estado_consistencia == "observado"
        )
        if mano: q2 = q2.filter(Huella.mano == mano)
        if etapa: q2 = q2.filter(Huella.etapa == etapa)
        for h, p in q2.all():
            result.append({
                "persona_id": p.id, "documento": p.documento, "nombres": p.nombres, "apellidos": p.apellidos, "metadatos": p.metadatos,
                "plantilla_b64": h.plantilla_b64, "firma": h.firma, "mano": h.mano, "etapa": h.etapa,
            })
    return result
