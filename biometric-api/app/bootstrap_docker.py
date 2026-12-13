"""Inicializa la institución del despliegue sin cargar datos operativos."""

from secrets import token_urlsafe

from sqlalchemy.orm import Session

from .config import settings
from .db import SessionLocal
from .models import Inquilino
from .security import hash_api_key


def initialize(db: Session, tenant_id: int) -> None:
    tenant = db.get(Inquilino, tenant_id)
    if tenant is None:
        db.add(Inquilino(id=tenant_id, nombre="Admisión", activo=True, configuracion={},
                        clave_api_hash=hash_api_key(token_urlsafe(32))))
    elif not tenant.activo:
        raise RuntimeError("La institución configurada para Docker está desactivada.")


def main() -> None:
    tenant_id = settings.PORTAL_TENANT_ID
    if tenant_id is None or tenant_id != settings.BIOMETRIC_LOOKUP_TENANT_ID:
        raise RuntimeError("Configure el mismo ID para el portal y la integración biométrica.")
    with SessionLocal.begin() as db:
        initialize(db, tenant_id)


if __name__ == "__main__":
    main()
