"""Crear la base configurada, migrar y vincular el cliente de escritorio local."""

import hashlib
from pathlib import Path
import subprocess
import sys

from sqlalchemy import create_engine, select
from sqlalchemy.engine import make_url

from app.config import settings


def main():
    url = make_url(settings.DATABASE_URL)
    if url.get_backend_name() != "mysql" or not url.database:
        raise SystemExit("Configure DATABASE_URL con mysql+pymysql y una base de datos.")
    # URL.set ignores None; _replace actually removes the database for bootstrap.
    server = create_engine(url._replace(database=None), pool_pre_ping=True)
    with server.connect() as connection:
        database = connection.dialect.identifier_preparer.quote_identifier(url.database)
        connection.exec_driver_sql(
            f"CREATE DATABASE IF NOT EXISTS {database} "
            "CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci"
        )
        connection.commit()
    server.dispose()
    root = Path(__file__).resolve().parent
    subprocess.run([sys.executable, "-m", "alembic", "upgrade", "head"],
                   cwd=root, check=True)

    from app.db import SessionLocal
    from app.models import Inquilino, Proceso

    if not settings.BIOMETRIC_DESKTOP_API_KEY:
        print("MySQL listo: tablas actualizadas.")
        return
    key_hash = hashlib.sha256(settings.BIOMETRIC_DESKTOP_API_KEY.encode()).hexdigest()
    with SessionLocal.begin() as db:
        tenant = db.scalar(select(Inquilino).where(Inquilino.clave_api_hash == key_hash))
        if tenant is None:
            tenant = Inquilino(nombre="Admision local", clave_api_hash=key_hash,
                               activo=True, configuracion={})
            db.add(tenant)
            db.flush()
        if not tenant.activo:
            raise RuntimeError("La institucion del escritorio esta desactivada; revise su configuracion.")
        process = db.scalar(select(Proceso).where(Proceso.inquilino_id == tenant.id))
        if process is None:
            db.add(Proceso(inquilino_id=tenant.id, codigo="P1",
                           nombre="Proceso local", estado="activo", ttl_cache=3600))
    print("MySQL listo: tablas actualizadas e institucion vinculada al escritorio.")


if __name__ == "__main__":
    main()
