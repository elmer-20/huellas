import base64
import binascii
import hashlib
import os
import threading
from collections import OrderedDict
from pathlib import Path

from cryptography.exceptions import InvalidTag
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.pbkdf2 import PBKDF2HMAC
from sqlalchemy.types import Text, TypeDecorator

from ..config import settings

SALT_SIZE = 32
NONCE_SIZE = 12
TAG_SIZE = 16
KEY_SIZE = 32  # AES-256
PBKDF2_ITERATIONS = 310_000

ENC_PREFIX = "enc:v1:"

_TEMPLATE_SALT = hashlib.sha256(b"biometric-api-v2:template-encryption:v1").digest()

_KEY_CACHE_MAX = 1024
_key_cache: OrderedDict[bytes, AESGCM] = OrderedDict()
_key_lock = threading.Lock()


class InvalidCiphertextError(Exception):
    """El ciphertext está corrupto o fue manipulado (falló la autenticación GCM)."""

def _derive_key(salt: bytes) -> AESGCM:
    kdf = PBKDF2HMAC(
        algorithm=hashes.SHA256(),
        length=KEY_SIZE,
        salt=salt,
        iterations=PBKDF2_ITERATIONS,
    )
    return AESGCM(kdf.derive(settings.SECRET_KEY.encode("utf-8")))


def _get_key(salt: bytes) -> AESGCM:
    with _key_lock:
        aes = _key_cache.get(salt)
        if aes is None:
            aes = _derive_key(salt)
            _key_cache[salt] = aes
            if len(_key_cache) > _KEY_CACHE_MAX:
                _key_cache.popitem(last=False)
        else:
            _key_cache.move_to_end(salt)
        return aes

def encrypt_bytes(data: bytes, salt: bytes | None = None) -> bytes:
    if salt is None:
        salt = os.urandom(SALT_SIZE)
    nonce = os.urandom(NONCE_SIZE)
    ct_with_tag = _get_key(salt).encrypt(nonce, data, None)
    ciphertext, tag = ct_with_tag[:-TAG_SIZE], ct_with_tag[-TAG_SIZE:]
    return salt + nonce + tag + ciphertext


def decrypt_bytes(blob: bytes) -> bytes:
    if len(blob) < SALT_SIZE + NONCE_SIZE + TAG_SIZE:
        raise InvalidCiphertextError("Ciphertext demasiado corto o formato inválido")
    salt = blob[:SALT_SIZE]
    nonce = blob[SALT_SIZE:SALT_SIZE + NONCE_SIZE]
    tag = blob[SALT_SIZE + NONCE_SIZE:SALT_SIZE + NONCE_SIZE + TAG_SIZE]
    ciphertext = blob[SALT_SIZE + NONCE_SIZE + TAG_SIZE:]
    try:
        return _get_key(salt).decrypt(nonce, ciphertext + tag, None)
    except InvalidTag as exc:
        raise InvalidCiphertextError("Ciphertext corrupto o manipulado (tag de autenticación inválido)") from exc


def verify_bytes(blob: bytes) -> bool:
    try:
        decrypt_bytes(blob)
        return True
    except InvalidCiphertextError:
        return False

def encrypt_file(input_path: str | Path, output_path: str | Path) -> str | Path:
    data = Path(input_path).read_bytes()
    Path(output_path).write_bytes(encrypt_bytes(data))
    return output_path


def decrypt_file(input_path: str | Path, output_path: str | Path) -> str | Path:
    data = decrypt_bytes(Path(input_path).read_bytes())
    Path(output_path).write_bytes(data)
    return output_path


def verify_file(input_path: str | Path) -> bool:
    return verify_bytes(Path(input_path).read_bytes())


def encrypt_text(value: str) -> str:
    blob = encrypt_bytes(value.encode("utf-8"), salt=_TEMPLATE_SALT)
    return ENC_PREFIX + base64.b64encode(blob).decode("ascii")


def decrypt_text(value: str) -> str:
    if not value.startswith(ENC_PREFIX):
        raise InvalidCiphertextError("El valor no tiene el prefijo de cifrado")
    try:
        blob = base64.b64decode(value[len(ENC_PREFIX):], validate=True)
    except (ValueError, binascii.Error) as exc:
        raise InvalidCiphertextError("Base64 inválido en valor cifrado") from exc
    return decrypt_bytes(blob).decode("utf-8")


def is_encrypted_text(value: str | None) -> bool:
    return bool(value) and value.startswith(ENC_PREFIX)


class EncryptedText(TypeDecorator):

    impl = Text
    cache_ok = True

    def load_dialect_impl(self, dialect):
        if dialect.name in ("mysql", "mariadb"):
            from sqlalchemy.dialects.mysql import LONGTEXT
            return dialect.type_descriptor(LONGTEXT())
        return dialect.type_descriptor(Text())

    def process_bind_param(self, value, dialect):
        if value is None or is_encrypted_text(value):
            return value
        return encrypt_text(value)

    def process_result_value(self, value, dialect):
        if value is None or not is_encrypted_text(value):
            return value
        return decrypt_text(value)
