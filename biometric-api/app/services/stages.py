import unicodedata

STAGES = {
    "inscripcion": "inscripcion",
    "registro": "inscripcion",
    "examen": "examen",
    "dia de examen": "examen",
    "dia del examen": "examen",
    "dia examen": "examen",
    "control biometrico": "control_biometrico",
}


def capture_type(stage: str | None) -> str | None:
    normalized = unicodedata.normalize("NFKD", stage or "").encode("ascii", "ignore").decode()
    return STAGES.get(" ".join(normalized.lower().replace("_", " ").split()))
