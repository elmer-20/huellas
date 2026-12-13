import sys
from secrets import token_urlsafe
import os

# Añadir la raíz del proyecto al path para que `app` sea importable
sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

from app.security import hash_api_key
from app.db import SessionLocal
from app.models import Inquilino, Proceso

api_key = token_urlsafe(32)

with SessionLocal() as db:
    t = Inquilino(
        nombre="Prueba",
        clave_api_hash=hash_api_key(api_key),
        activo=True,
        configuracion={ 
            "umbral": 80.0, "auto_validar": True, "limite_tasa": 1000
        }
        
    )

    db.add(t)
    db.flush()

    p = Proceso(
        inquilino_id=t.id,
        codigo="P1",
        nombre="Proceso Prueba",
        estado="activo",
        ttl_cache=3600
    )

    db.add(p)
    db.commit()

    print("API Key:", api_key)
    print("tenant_id:", t.id, "| proceso_id:", p.id)