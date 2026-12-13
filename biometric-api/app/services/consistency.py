"""Validación de consistencia biométrica.

La consistencia responde: ¿esta huella es realmente de esta persona?
Compara una huella nueva contra TODAS las huellas de referencia de la persona.
Si NINGUNA coincide (score < umbral) → INCONSISTENTE.

Esto es DISTINTO de la identificación 1:N (¿a quién pertenece esta huella en
todo el proceso?), que vive en matcher.py.
"""

import logging

from sqlalchemy.orm import Session

from ..models import HuellaReferencia
from .fingerprint import verify_templates_with_threshold

logger = logging.getLogger(__name__)


def validate_single(
    db: Session,
    tenant_id: int,
    persona_id: int,
    template_b64: str,
    mano: str,
    dedo: str,
    threshold: float,
) -> dict:
    """
    Valida UNA huella contra las huellas de referencia de la MISMA mano/dedo.

    Solo compara izquierda-índice vs izquierda-índice, derecha-índice vs derecha-índice, etc.
    Si no hay referencia para esa mano/dedo, se considera primera captura → consistente.

    Returns:
        {"consistente": bool, "puntaje": float, "mensaje": str, "detalles": [...]}
    """
    refs = (
        db.query(HuellaReferencia)
        .filter(
            HuellaReferencia.inquilino_id == tenant_id,
            HuellaReferencia.persona_id == persona_id,
            HuellaReferencia.mano == mano,
            HuellaReferencia.dedo == dedo,
        )
        .all()
    )

    if not refs:
        return {
            "consistente": True,
            "puntaje": 0.0,
            "mensaje": f"Sin referencia previa para {mano}-{dedo} — primera captura, se toma como base",
            "detalles": [],
        }

    best_score = 0.0
    detalles = []

    for ref in refs:
        result = verify_templates_with_threshold(template_b64, ref.plantilla_b64, threshold)
        score = result["score"]
        if score > best_score:
            best_score = score
        detalles.append({
            "huella_referencia_id": ref.id,
            "mano": ref.mano,
            "dedo": ref.dedo,
            "puntaje": score,
            "consistente": result["matched"],
        })

    consistente = best_score >= threshold
    return {
        "consistente": consistente,
        "puntaje": round(best_score, 2),
        "mensaje": "Consistencia validada" if consistente else "Huella inconsistente con las referencias de la persona",
        "detalles": detalles,
    }


def validate_batch(
    db: Session,
    tenant_id: int,
    persona_id: int,
    huellas: list[dict],
    threshold: float,
) -> dict:
    """
    Valida un lote de huellas de una inscripción.

    Para cada huella:
    1. Compara contra las huellas de referencia de la persona.
    2. Compara contra las demás huellas del mismo lote (misma mano/dedo).

    Returns:
        {"consistente": bool, "total": int, "huellas": [...]}
    """
    results = []
    all_consistent = True

    for h in huellas:
        tpl = h["plantilla_b64"]
        res = validate_single(db, tenant_id, persona_id, tpl, h["mano"], h["dedo"], threshold)

        # Si hay referencias y no coincidió → inconsistente
        if res["detalles"] and not res["consistente"]:
            all_consistent = False

        results.append({
            "mano": h["mano"],
            "dedo": h["dedo"],
            "consistente": res["consistente"],
            "puntaje": res["puntaje"],
        })

    # Cross-validation: dos huellas del mismo mano+dedo en el lote deben coincidir entre sí
    for i in range(len(huellas)):
        for j in range(i + 1, len(huellas)):
            h1, h2 = huellas[i], huellas[j]
            if h1["mano"] == h2["mano"] and h1["dedo"] == h2["dedo"]:
                result = verify_templates_with_threshold(h1["plantilla_b64"], h2["plantilla_b64"], threshold)
                if not result["matched"]:
                    all_consistent = False
                    logger.warning(
                        "Cross-validation falló: persona_id=%d mano=%s dedo=%s score=%s",
                        persona_id, h1["mano"], h1["dedo"], result["score"],
                    )

    return {
        "consistente": all_consistent,
        "total": len(huellas),
        "huellas": results,
    }
