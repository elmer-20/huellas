"""Wrapper de SourceAFIS vía JPype — reutilizado del backend v1.

Expone:
  extract_template(imagen_bytes, dpi) → str (base64)
  verify_templates_with_threshold(probe_b64, candidate_b64, threshold) → {"matched": bool, "score": float}
  identify(probe_b64, candidates, threshold) → dict | None
  identify_all(probe_b64, candidates, threshold) → list[dict]
  compute_signature(template_b64) → str (12 valores)
  signature_distance(sig_a, sig_b) → float
  add_to_cache(id, mano, template_b64)
  clear_cache()
"""

import base64
import concurrent.futures
import glob
import json
import logging
import math
import os
import threading

import jpype

from ..config import settings

logger = logging.getLogger(__name__)

JARS_DIR = settings.JARS_DIR

_jvm_started = False
_jvm_lock = threading.Lock()

# Caché en memoria: (ns, id, mano) → FingerprintTemplate (objeto Java)
# ns = "p" (persona_id en verify_1n) o "h" (huella_id en search_history) para evitar colisión persona 1 == huella 1
_template_cache: dict[tuple[str, int, str], object] = {}


def _ensure_jvm():
    """Inicia la JVM con los JARs de SourceAFIS si no está corriendo."""
    global _jvm_started
    if _jvm_started:
        return

    jar_files = glob.glob(os.path.join(JARS_DIR, "*.jar"))
    if not jar_files:
        raise RuntimeError(f"No se encontraron JARs en {JARS_DIR}. Ejecuta download_jars.py en el backend v1.")

    with _jvm_lock:
        if not _jvm_started:
            jpype.startJVM(classpath=jar_files, convertStrings=True)
            _jvm_started = True
    logger.info("JVM iniciada con %d JARs de SourceAFIS", len(jar_files))


def _get_cached_template(obj_id: int, mano: str, template_b64: str, ns: str = "p"):
    """Devuelve un FingerprintTemplate desde el caché, deserializándolo si no existe."""
    key = (ns, obj_id, mano)
    if key not in _template_cache:
        FingerprintTemplate = jpype.JClass("com.machinezoo.sourceafis.FingerprintTemplate")
        _template_cache[key] = FingerprintTemplate(base64_to_template_bytes(template_b64))
    return _template_cache[key]


def add_to_cache(obj_id: int, mano: str, template_b64: str, ns: str = "p"):
    """Agrega un template al caché en memoria."""
    _ensure_jvm()
    FingerprintTemplate = jpype.JClass("com.machinezoo.sourceafis.FingerprintTemplate")
    _template_cache[(ns, obj_id, mano)] = FingerprintTemplate(base64_to_template_bytes(template_b64))


def invalidate_cache(obj_id: int, mano: str, ns: str = "p"):
    """Invalida una entrada del caché (usado al reemplazar una referencia en enroll)."""
    _template_cache.pop((ns, obj_id, mano), None)


def clear_cache():
    """Vacía el caché de templates."""
    _template_cache.clear()
    logger.info("Caché de templates vaciado")


def extract_template(image_bytes: bytes, dpi: int = 500) -> str:
    """Extrae un template desde una imagen de huella. Devuelve base64."""
    _ensure_jvm()

    FingerprintImage = jpype.JClass("com.machinezoo.sourceafis.FingerprintImage")
    FingerprintTemplate = jpype.JClass("com.machinezoo.sourceafis.FingerprintTemplate")
    FingerprintImageOptions = jpype.JClass("com.machinezoo.sourceafis.FingerprintImageOptions")

    options = FingerprintImageOptions().dpi(dpi)
    image = FingerprintImage(image_bytes, options)
    template = FingerprintTemplate(image)
    raw = template.toByteArray()
    return base64.b64encode(bytes(raw)).decode("utf-8")


def base64_to_template_bytes(template_b64: str) -> bytes:
    """Deserializa un template desde base64 a bytes binarios."""
    return base64.b64decode(template_b64)


def score_exam_templates(probe_b64: str, candidates) -> dict[int, float]:
    """Comparación exhaustiva del examen, reutilizando el matcher y referencias por huella."""
    _ensure_jvm()
    Template = jpype.JClass("com.machinezoo.sourceafis.FingerprintTemplate")
    Matcher = jpype.JClass("com.machinezoo.sourceafis.FingerprintMatcher")
    matcher = Matcher(Template(base64_to_template_bytes(probe_b64)))
    return {h.id: round(float(matcher.match(_get_cached_template(h.id, h.mano, h.plantilla_b64, "exam"))), 2)
            for h in candidates}


def compute_signature(template_b64: str) -> str:
    """
    Computa una firma de patrón dactilar: histograma de direcciones (8 bins)
    + distribución espacial (4 cuadrantes) = 12 valores normalizados.
    Usada para pre-filtrar candidatos en identificación 1:N.
    """
    _ensure_jvm()

    FingerprintTemplate = jpype.JClass("com.machinezoo.sourceafis.FingerprintTemplate")

    tpl = FingerprintTemplate(base64_to_template_bytes(template_b64))
    data = json.loads(tpl.serialize())

    dirs = data["directions"]
    xs = data["positionsX"]
    ys = data["positionsY"]
    n = len(dirs)

    if n == 0:
        return "0,0,0,0,0,0,0,0,0,0,0,0"

    # Histograma de direcciones (8 bins de 45°), normalización circular
    mean_sin = sum(math.sin(d) for d in dirs) / n
    mean_cos = sum(math.cos(d) for d in dirs) / n
    mean_dir = math.atan2(mean_sin, mean_cos)

    dir_bins = [0] * 8
    for d in dirs:
        norm = (d - mean_dir) % (2 * math.pi)
        bin_idx = int(norm / (2 * math.pi / 8)) % 8
        dir_bins[bin_idx] += 1

    # Distribución espacial (4 cuadrantes)
    cx = sum(xs) / n
    cy = sum(ys) / n
    quad = [0, 0, 0, 0]
    for x, y in zip(xs, ys):
        if x < cx and y < cy:
            quad[0] += 1
        elif x >= cx and y < cy:
            quad[1] += 1
        elif x < cx and y >= cy:
            quad[2] += 1
        else:
            quad[3] += 1

    dir_norm = [v / n for v in dir_bins]
    quad_norm = [v / n for v in quad]
    return ",".join(f"{v:.4f}" for v in dir_norm + quad_norm)


def signature_distance(sig_a: str, sig_b: str) -> float:
    """Distancia L1 entre dos firmas (menor = más similar)."""
    a = [float(x) for x in sig_a.split(",")]
    b = [float(x) for x in sig_b.split(",")]
    return sum(abs(a[i] - b[i]) for i in range(len(a)))


def _verify_templates_legacy(probe_b64: str, candidate_b64: str, candidate_id: int = None, mano: str = None) -> dict:
    """Comparación 1:1 legacy con umbral por defecto (no usar en endpoints nuevos)."""
    _ensure_jvm()

    FingerprintTemplate = jpype.JClass("com.machinezoo.sourceafis.FingerprintTemplate")
    FingerprintMatcher = jpype.JClass("com.machinezoo.sourceafis.FingerprintMatcher")

    probe = FingerprintTemplate(base64_to_template_bytes(probe_b64))

    if candidate_id is not None and mano is not None:
        candidate = _get_cached_template(candidate_id, mano, candidate_b64)
    else:
        candidate = FingerprintTemplate(base64_to_template_bytes(candidate_b64))

    matcher = FingerprintMatcher(probe)
    score = float(matcher.match(candidate))
    return {"matched": score >= settings.DEFAULT_MATCH_THRESHOLD, "score": round(score, 2)}


def verify_templates_with_threshold(probe_b64: str, candidate_b64: str, threshold: float) -> dict:
    """Comparación 1:1 con umbral explícito (sin caché)."""
    _ensure_jvm()

    FingerprintTemplate = jpype.JClass("com.machinezoo.sourceafis.FingerprintTemplate")
    FingerprintMatcher = jpype.JClass("com.machinezoo.sourceafis.FingerprintMatcher")

    probe = FingerprintTemplate(base64_to_template_bytes(probe_b64))
    candidate = FingerprintTemplate(base64_to_template_bytes(candidate_b64))
    matcher = FingerprintMatcher(probe)
    score = float(matcher.match(candidate))
    return {"matched": score >= threshold, "score": round(score, 2)}


def identify(probe_b64: str, candidates: list[dict], threshold: float = 40.0) -> dict | None:
    """
    Identificación 1:N con multi-threading y caché en memoria.
    Devuelve el mejor match si supera el threshold, o None.
    """
    _ensure_jvm()

    FingerprintTemplate = jpype.JClass("com.machinezoo.sourceafis.FingerprintTemplate")

    probe = FingerprintTemplate(base64_to_template_bytes(probe_b64))

    if not candidates:
        return None

    num_threads = min(os.cpu_count() or 4, len(candidates))
    if num_threads <= 1 or len(candidates) < 100:
        return _match_chunk(probe, candidates, threshold)

    chunk_size = (len(candidates) + num_threads - 1) // num_threads
    chunks = [candidates[i:i + chunk_size] for i in range(0, len(candidates), chunk_size)]

    logger.info("identify: %d candidatos en %d threads (chunk=%d)", len(candidates), len(chunks), chunk_size)

    executor = concurrent.futures.ThreadPoolExecutor(max_workers=num_threads)
    futures = [executor.submit(_match_chunk, probe, chunk, threshold) for chunk in chunks]

    best_overall = None
    for future in concurrent.futures.as_completed(futures):
        result = future.result()
        if result:
            if best_overall is None or result["score"] > best_overall["score"]:
                best_overall = result
            if best_overall["score"] >= threshold:
                break

    executor.shutdown(wait=False, cancel_futures=True)

    if best_overall and best_overall["score"] >= threshold:
        return best_overall
    return None


def identify_all(probe_b64: str, candidates: list[dict], threshold: float = 40.0) -> list[dict]:
    """Identificación 1:N que devuelve TODAS las coincidencias >= threshold."""
    _ensure_jvm()

    FingerprintTemplate = jpype.JClass("com.machinezoo.sourceafis.FingerprintTemplate")

    probe = FingerprintTemplate(base64_to_template_bytes(probe_b64))
    if not candidates:
        return []

    num_threads = min(os.cpu_count() or 4, len(candidates))
    if num_threads <= 1 or len(candidates) < 100:
        return _match_all_chunk(probe, candidates, threshold)

    chunk_size = (len(candidates) + num_threads - 1) // num_threads
    chunks = [candidates[i:i + chunk_size] for i in range(0, len(candidates), chunk_size)]

    executor = concurrent.futures.ThreadPoolExecutor(max_workers=num_threads)
    futures = [executor.submit(_match_all_chunk, probe, chunk, threshold) for chunk in chunks]
    results: list[dict] = []
    for future in concurrent.futures.as_completed(futures):
        results.extend(future.result())
    executor.shutdown(wait=False, cancel_futures=True)
    return results


def _match_chunk(probe, candidates: list[dict], threshold: float) -> dict | None:
    """Compara un chunk de candidatos contra el probe en un hilo."""
    FingerprintMatcher = jpype.JClass("com.machinezoo.sourceafis.FingerprintMatcher")

    matcher = FingerprintMatcher(probe)
    best_score = 0.0
    best_match = None

    for candidate in candidates:
        try:
            candidate_tpl = _get_cached_template(
                candidate["id"], candidate["mano"], candidate["template"], candidate.get("ns", "p")
            )
            score = float(matcher.match(candidate_tpl))
            if score > best_score:
                best_score = score
                best_match = candidate
                if score >= threshold:
                    return {
                        "id": best_match["id"],
                        "nombre": best_match.get("nombre", ""),
                        "score": round(score, 2),
                        "meta": best_match.get("meta"),
                    }
        except Exception:
            continue

    if best_match and best_score > 0:
        return {
            "id": best_match["id"],
            "nombre": best_match.get("nombre", ""),
            "score": round(best_score, 2),
            "meta": best_match.get("meta"),
        }
    return None


def _match_all_chunk(probe, candidates: list[dict], threshold: float) -> list[dict]:
    """Devuelve TODAS las coincidencias >= threshold de un chunk."""
    FingerprintMatcher = jpype.JClass("com.machinezoo.sourceafis.FingerprintMatcher")

    matcher = FingerprintMatcher(probe)
    out = []
    for candidate in candidates:
        try:
            candidate_tpl = _get_cached_template(
                candidate["id"], candidate["mano"], candidate["template"], candidate.get("ns", "p")
            )
            score = float(matcher.match(candidate_tpl))
            if score >= threshold:
                out.append({
                    "id": candidate["id"],
                    "nombre": candidate.get("nombre", ""),
                    "score": round(score, 2),
                    "meta": candidate.get("meta"),
                })
        except Exception:
            continue
    return out
