"""Comprobar conexiones y una extraccion/comparacion real con SourceAFIS."""

from io import BytesIO
from pathlib import Path

import redis
from alembic.migration import MigrationContext
from alembic.script import ScriptDirectory
from PIL import Image
from sqlalchemy import text

from app.config import settings
from app.db import engine
from app.services.fingerprint import (
    compute_signature,
    extract_template,
    verify_templates_with_threshold,
)


def main():
    expected_revisions = set(ScriptDirectory(str(Path(__file__).resolve().parent / "alembic")).get_heads())
    with engine.connect() as connection:
        assert connection.scalar(text("SELECT 1")) == 1
        revisions = set(MigrationContext.configure(connection).get_current_heads())
        if revisions != expected_revisions:
            current = ", ".join(sorted(revisions)) or "sin migraciones"
            expected = ", ".join(sorted(expected_revisions))
            raise RuntimeError(f"MySQL tiene {current}; se espera {expected}. Ejecute Preparar-MySQL.ps1.")
    print(f"MySQL OK (migracion {', '.join(sorted(revisions))})")
    client = redis.from_url(settings.REDIS_URL, protocol=2,
                            socket_connect_timeout=3, socket_timeout=3)
    assert client.ping()
    print("Redis OK")
    # Una imagen vacía comprueba el motor sin usar huellas de postulantes.
    with BytesIO() as sample:
        Image.new("RGB", (256, 256), "white").save(sample, format="PNG")
        template = extract_template(sample.getvalue())
    signature = compute_signature(template)
    if signature.split(",") != ["0"] * 12:
        raise RuntimeError("SourceAFIS detecto caracteristicas en una imagen vacia.")
    result = verify_templates_with_threshold(template, template, 40.0)
    if result["matched"] or result["score"] != 0:
        raise RuntimeError("SourceAFIS produjo una coincidencia con una imagen vacia.")
    print("SourceAFIS OK (extraccion, firma y comparacion con imagen sintetica)")
    print("El lector fisico y el registro completo deben comprobarse desde el escritorio.")


if __name__ == "__main__":
    main()
