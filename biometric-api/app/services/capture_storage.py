import base64
from pathlib import Path
from tempfile import NamedTemporaryFile

from ..config import settings
from . import crypto


def storage_root() -> Path:
    return (Path(__file__).resolve().parents[2] / settings.STORAGE_DIR).resolve()


def save_image(data: bytes, tenant_id: int, person_id: int, capture_id: int | str) -> str:
    extension = "jpg" if data.startswith(b"\xff\xd8") else "bmp" if data.startswith(b"BM") else "png"
    root = storage_root()
    directory = root / str(tenant_id) / str(person_id)
    directory.mkdir(parents=True, exist_ok=True)
    path = directory / f"{capture_id}.{extension}"
    encrypted = crypto.encrypt_bytes(data)
    with NamedTemporaryFile(dir=directory, delete=False) as stream:
        temporary = Path(stream.name)
        try:
            stream.write(encrypted)
        except Exception:
            stream.close()
            temporary.unlink(missing_ok=True)
            raise
    try:
        temporary.replace(path)
    finally:
        temporary.unlink(missing_ok=True)
    return path.relative_to(root).as_posix()


def save_exam_capture(data: bytes, tenant_id: int, person_id: int | None, control_id: str) -> str:
    return "archivo:" + save_image(data, tenant_id, person_id or 0, f"examen-{control_id}")


def exam_capture_b64(attempt) -> str:
    value = attempt.captura_b64
    if not value.startswith("archivo:"):
        return value
    root = storage_root()
    path = (root / value.removeprefix("archivo:")).resolve()
    if not path.is_relative_to(root) or not path.is_file():
        return ""
    return base64.b64encode(crypto.decrypt_bytes(path.read_bytes())).decode()
