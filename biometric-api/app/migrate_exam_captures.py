"""Mueve las capturas de examen existentes al almacenamiento de huellas."""

import base64

from sqlalchemy import select
from sqlalchemy.orm import Session

from .db import SessionLocal
from .exam_models import ExamAttempt
from .services.capture_storage import exam_capture_b64, save_exam_capture


def migrate(db: Session, batch_size: int = 100) -> tuple[int, int]:
    moved = existing = 0
    cursor = None
    while True:
        query = select(ExamAttempt).order_by(ExamAttempt.id).limit(batch_size).with_for_update()
        if cursor is not None:
            query = query.where(ExamAttempt.id > cursor)
        try:
            rows = db.scalars(query).all()
            if not rows:
                db.rollback()
                return moved, existing
            cursor = rows[-1].id
            for row in rows:
                value = row.captura_b64
                if value.startswith("archivo:"):
                    if not exam_capture_b64(row):
                        raise RuntimeError(f"Archivo de captura ausente para el control {row.id}")
                    existing += 1
                    continue
                data = base64.b64decode(value, validate=True)
                if not data:
                    raise RuntimeError(f"Captura vacía para el control {row.id}")
                row.captura_b64 = save_exam_capture(data, row.inquilino_id, row.persona_id, row.id)
                if base64.b64decode(exam_capture_b64(row), validate=True) != data:
                    raise RuntimeError(f"No se pudo verificar la captura del control {row.id}")
                moved += 1
            db.commit()
        except Exception:
            db.rollback()
            raise


def main() -> None:
    with SessionLocal() as db:
        moved, existing = migrate(db)
    print(f"Capturas migradas: {moved}. Archivos existentes verificados: {existing}.")


if __name__ == "__main__":
    main()
