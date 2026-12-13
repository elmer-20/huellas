"""Contenedores comprimidos con cifrado autenticado por entrada."""
import gzip
import base64
import hashlib
import hmac
import io
import json
import os
import sqlite3
from contextlib import closing
from zipfile import ZIP_STORED, ZipFile

from cryptography.hazmat.primitives.ciphers.aead import AESGCM

from ..config import settings

ITERATIONS = 310_000
MAX_ENTRY = 24 * 1024 * 1024


def password_key(password, salt):
    return hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, ITERATIONS)


def result_key(package_id, tenant_id, process_id, username):
    scope = f"exam-result-v1:{package_id}:{tenant_id}:{process_id}:{username}"
    return hmac.digest(settings.SECRET_KEY.encode(), scope.encode(), "sha256")


def encrypt_entry(name, key, content):
    nonce = os.urandom(12)
    encrypted = AESGCM(key).encrypt(nonce, gzip.compress(content, compresslevel=1), name.encode())
    return nonce + encrypted


def write_entry(archive, name, key, content):
    archive.writestr(name, encrypt_entry(name, key, content))


def read_entry(archive, name, key):
    if archive.getinfo(name).file_size > MAX_ENTRY:
        raise ValueError("La entrada del paquete supera el tamaño permitido.")
    return decrypt_entry(name, key, archive.read(name))


def decrypt_entry(name, key, encrypted):
    if len(encrypted) > MAX_ENTRY:
        raise ValueError("La entrada del paquete supera el tamaño permitido.")
    content = AESGCM(key).decrypt(encrypted[:12], encrypted[12:], name.encode())
    with gzip.GzipFile(fileobj=io.BytesIO(content)) as entry:
        data = entry.read(MAX_ENTRY + 1)
    if len(data) > MAX_ENTRY:
        raise ValueError("La entrada del paquete supera el tamaño permitido.")
    return data


def create_roster(path, password, manifest, candidates):
    salt = os.urandom(16)
    key = password_key(password, salt)
    entries = []
    photos = fingerprints = 0
    with ZipFile(path, "w", compression=ZIP_STORED) as archive:
        archive.writestr("salt", salt)
        write_entry(archive, "manifest.json", key, json.dumps(manifest).encode())
        for candidate in candidates:
            name = f"candidatos/{candidate['dni']}.json"
            write_entry(archive, name, key, json.dumps(candidate).encode())
            entries.append(name)
            photos += bool(candidate.get("foto_b64"))
            fingerprints += any(h["proceso_id"] == manifest["proceso_id"] for h in candidate["huellas"])
        write_entry(archive, "candidatos.json", key, json.dumps(entries).encode())
    return len(entries), photos, fingerprints


def create_sqlite_roster(path, manifest, candidates, operators):
    key = os.urandom(32)
    count = photos = fingerprints = images = 0
    with closing(sqlite3.connect(path)) as db, db:
        db.executescript("""
            CREATE TABLE metadatos (nombre TEXT PRIMARY KEY, datos BLOB NOT NULL) WITHOUT ROWID;
            CREATE TABLE operadores (usuario TEXT PRIMARY KEY, sal BLOB NOT NULL, acceso BLOB NOT NULL) WITHOUT ROWID;
            CREATE TABLE operadores_admin (
                usuario TEXT PRIMARY KEY, nombre TEXT NOT NULL, rol TEXT NOT NULL,
                activo INTEGER NOT NULL, acceso BLOB NOT NULL
            ) WITHOUT ROWID;
            CREATE TABLE postulantes (
                dni TEXT PRIMARY KEY,
                nombres TEXT NOT NULL,
                proceso TEXT NOT NULL,
                programa TEXT NOT NULL,
                pabellon TEXT NOT NULL,
                aula TEXT NOT NULL,
                asiento TEXT NOT NULL DEFAULT '',
                modalidad TEXT NOT NULL DEFAULT '',
                incidente INTEGER NOT NULL,
                foto BLOB NOT NULL
            ) WITHOUT ROWID;
            CREATE TABLE distribucion_local (
                dni TEXT PRIMARY KEY,
                nombres TEXT NOT NULL,
                programa TEXT NOT NULL,
                pabellon TEXT NOT NULL,
                aula TEXT NOT NULL,
                asiento TEXT NOT NULL DEFAULT ''
            ) WITHOUT ROWID;
            CREATE TABLE huellas (dni TEXT PRIMARY KEY, datos BLOB NOT NULL) WITHOUT ROWID;
            CREATE TABLE imagenes_huellas (ruta TEXT PRIMARY KEY, datos BLOB NOT NULL) WITHOUT ROWID;
            CREATE TRIGGER registrar_distribucion_local
            AFTER UPDATE OF nombres, programa, pabellon, aula, asiento ON postulantes
            WHEN OLD.nombres <> NEW.nombres OR OLD.programa <> NEW.programa
              OR OLD.pabellon <> NEW.pabellon OR OLD.aula <> NEW.aula OR OLD.asiento <> NEW.asiento
            BEGIN
                INSERT OR REPLACE INTO distribucion_local (dni, nombres, programa, pabellon, aula, asiento)
                VALUES (NEW.dni, NEW.nombres, NEW.programa, NEW.pabellon, NEW.aula, NEW.asiento);
            END;
        """)
        for user, stored_credential, access in operators:
            salt, user_key = map(bytes.fromhex, stored_credential.split(":"))
            full_access = {
                **access, "clave_padron": key.hex(),
            }
            envelope = encrypt_entry(f"operadores/{user}", user_key, json.dumps(full_access).encode())
            db.execute("INSERT INTO operadores VALUES (?, ?, ?)", (user, salt, envelope))
            admin_envelope = encrypt_entry(f"operadores-admin/{user}", key, json.dumps(full_access).encode())
            db.execute("INSERT INTO operadores_admin VALUES (?, ?, ?, 1, ?)",
                       (user, access["operador"], access.get("rol", "operador"), admin_envelope))
        for candidate in candidates:
            dni = candidate["dni"]
            prints = candidate["huellas"]
            photo = base64.b64decode(candidate["foto_b64"], validate=True)
            db.execute("INSERT INTO postulantes VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
                       (dni, candidate["nombres"], candidate["proceso"], candidate["programa"],
                        candidate["pabellon"], candidate["aula"], candidate.get("asiento", ""),
                        candidate.get("modalidad", ""), int(candidate["incidente"]), photo))
            if prints:
                templates = []
                for item in prints:
                    image = item.get("imagen_b64")
                    if not image:
                        raise ValueError(f"Falta la imagen original de la huella {item['id']} del postulante {dni}.")
                    raw = base64.b64decode(image, validate=True)
                    extension = "jpg" if raw.startswith(b"\xff\xd8\xff") else "bmp" if raw.startswith(b"BM") else "png"
                    image_path = f"imagenes-huellas/{dni}/{item['id']}.{extension}"
                    db.execute("INSERT INTO imagenes_huellas VALUES (?, ?)",
                               (image_path, raw))
                    images += 1
                    templates.append({field: value for field, value in item.items() if field != "imagen_b64"} | {
                        "imagen_path": image_path})
                data = json.dumps(templates).encode()
                db.execute("INSERT INTO huellas VALUES (?, ?)", (dni, data))
            count += 1
            photos += bool(candidate.get("foto_b64"))
            fingerprints += any(h["proceso_id"] == manifest["proceso_id"] for h in prints)
        metadata = encrypt_entry("proceso", key, json.dumps({**manifest, "inscritos": count}).encode())
        db.execute("INSERT INTO metadatos VALUES ('proceso', ?)", (metadata,))
    return count, photos, fingerprints, images
