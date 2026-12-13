# Biometric API v2

API biométrica multi-tenant para identificación de huellas dactilares con SourceAFIS.

## Inicio con MySQL de Laragon (Windows)

1. Inicie MySQL desde Laragon.
2. Revise `DATABASE_URL` en `.env`. Se configuró MySQL local, puerto 3306,
   usuario root sin contraseña y base `biometric`. Si usa otra contraseña,
   codifique sus caracteres especiales para una URL. No cambie `SECRET_KEY`
   si conserva huellas cifradas anteriores.
3. Desde PowerShell, en esta carpeta: `powershell -ExecutionPolicy Bypass -File .\Preparar-MySQL.ps1`.
   Instala las dependencias, crea la base si falta, ejecuta Alembic y vincula
   una institución a la clave del escritorio. Se puede repetir sin duplicarla.
4. Prepare Redis y los JAR de SourceAFIS, y configure `REDIS_URL` y `JARS_DIR`.
5. Ejecute `powershell -ExecutionPolicy Bypass -File .\Iniciar-API.ps1`.
6. Abra `http://127.0.0.1:8080/docs` y después `..\Iniciar.cmd`.

El cambio crea una base en MySQL; no copia registros desde PostgreSQL.
La captura y comparación requieren además el lector y SourceAFIS.
Las fechas se guardan en UTC y las plantillas cifradas usan LONGTEXT.

### Paquete de examen sin conexión

Antes de descargarlo, cada inscrito debe tener foto y al menos una huella del
proceso con su imagen original disponible. La descarga se detiene e identifica
al DNI y la huella faltantes si no se cumple; no entrega padrones incompletos.
El ZIP incluye el instalador de escritorio, el padrón cifrado con los datos del
proceso, inscritos, operadores, fotos, plantillas e imágenes originales en
`imagenes-huellas/`. Las asistencias se exportan desde cada puesto y se importan
al servidor cuando vuelva la conexión.

## Stack

- **FastAPI** + **SQLAlchemy 2.0** (MySQL vía PyMySQL)
- **Redis** para caché de procesos activos
- **SourceAFIS** (Java vía JPype) — motor AFIS open-source
- **Pydantic v2** + **pydantic-settings**
- **Alembic** para migraciones
- **SHA-256** para hash de API keys

## Requisitos

- Python 3.10+
- Java 17+ (JDK o JRE)
- MySQL 8.0.13+ (Laragon)
- Redis 6+
- JARs de SourceAFIS (ver `backend/jars/` del v1)

## Instalación

```bash
# Crear entorno virtual
python -m venv venv
source venv/bin/activate  # Linux/Mac
# venv\Scripts\activate   # Windows

# Instalar dependencias
pip install -e .

# Copiar configuración
cp .env.example .env
# Editar .env con tus credenciales de MySQL y Redis
```

## Configuración

Variables de entorno (archivo `.env`):

| Variable | Descripción | Valor por defecto |
|----------|-------------|-------------------|
| `DATABASE_URL` | URL de conexión MySQL | `mysql+pymysql://root@127.0.0.1:3306/biometric?charset=utf8mb4` |
| `REDIS_URL` | URL de conexión Redis | `redis://localhost:6379/0` |
| `SECRET_KEY` | Clave secreta de la aplicación | `cambia-esto-en-produccion` |
| `JARS_DIR` | Ruta a los JARs de SourceAFIS | `../backend/jars` |
| `DEFAULT_MATCH_THRESHOLD` | Umbral de match por defecto | `40.0` |
| `DEFAULT_DPI` | DPI por defecto para extracción | `500` |
| `SIGNATURE_PREFILTER_RATIO` | % de candidatos a conservar en pre-filtro | `0.3` |
| `SIGNATURE_PREFILTER_MIN` | Mínimo de candidatos tras pre-filtro | `100` |
| `RATE_LIMIT_WINDOW` | Ventana de tiempo para rate limit (segundos) | `60` |
| `LOG_LEVEL` | Nivel de logging | `INFO` |
| `CORS_ORIGINS` | Orígenes CORS permitidos (separados por coma) | `http://localhost:3000,http://localhost:5173` |

## Migraciones

```bash
# Crear la base de datos en MySQL
mysql -u root -e "CREATE DATABASE biometric CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci"

# Ejecutar migración inicial (crea las 7 tablas)
alembic upgrade head
```

Si la base ya contiene capturas de examen, ejecute desde `biometric-api` con la
API detenida y la configuración de producción cargada:

```bash
python -m app.migrate_exam_captures
```

El comando conserva el ID y el estado del control, verifica la imagen cifrada
en `STORAGE_DIR` y registra su ruta en MySQL. Puede ejecutarse de nuevo para
verificar que quedan cero capturas por migrar.

### Despliegue limpio con Docker

Para instalar este sistema junto al sistema existente en `10.1.20.16`, ejecute
`sudo bash desplegar.sh --carpeta` desde la raíz del repositorio. Esta instancia
usa el proyecto Compose `biometrico-huellas` y sus propios volúmenes de MySQL y
huellas. El script genera `biometric-api/.env.produccion` únicamente en el
primer arranque y escucha en `127.0.0.1:8083`.

Dentro del bloque `server` de Nginx que ya recibe el tráfico de ese dominio,
agregue esta única directiva y valide con `sudo nginx -t` antes de recargar:

```nginx
include /opt/huellas/biometric-api/nginx/huellas-carpeta.conf;
```

El proxy institucional debe encaminar HTTPS para `/biometrico/huellas/` a ese
Nginx conservando el dominio y la ruta, y redirigir el HTTP público a HTTPS. El
portal queda en `https://biometrico.unap.edu.pe/biometrico/huellas/portal/` y
el POST de integración en
`https://biometrico.unap.edu.pe/biometrico/huellas/v2/biometria/consulta/huellas`.
La descarga de Windows incorpora la URL con prefijo. Use `--carpeta` también
en las actualizaciones. El servidor requiere Docker con Compose, Bash, OpenSSL
y curl.

El modo sin argumentos está destinado a un servidor dedicado. Usa Caddy y
requiere que las conexiones públicas al
dominio en los puertos 80 y 443 se reenvíen a `10.1.20.16`. Si la universidad ya
termina HTTPS en un proxy separado, ejecute `bash desplegar.sh --proxy-institucional`
y dirija ese proxy a `10.1.20.16:8080`. Limite el acceso a ese puerto al proxy
institucional. Si tiene una cadena y clave TLS para el dominio y será Caddy
quien termine HTTPS, use `bash desplegar.sh --certificado cadena.pem clave.pem`.

### Despliegue manual con Docker

En el servidor, copie el código de `biometric-api`. Si desea habilitar la descarga
de Windows, copie además el ZIP a `distribucion/AdmisionBiometrica-win-x86.zip`.
Desde la carpeta `biometric-api`:

```bash
cp .env.docker.example .env.docker
chmod 600 .env.docker
```

Complete los cuatro secretos de `.env.docker` con valores diferentes generados
con `openssl rand -hex 32`. Conserve `SECRET_KEY` para poder leer las futuras
huellas cifradas. Configure `DESKTOP_API_URL` con la URL pública HTTPS, por
ejemplo `https://biometria.ejemplo.edu.pe`. El proxy HTTPS del servidor debe
reenviar ese dominio a `http://127.0.0.1:8080`.

```bash
docker compose --env-file .env.docker config --quiet
docker compose --env-file .env.docker up -d --build
docker compose --env-file .env.docker ps
curl -fsS http://127.0.0.1:8080/health
```

Para un despliegue desde cero, use un servidor nuevo o un nombre de proyecto
Compose que no exista en ese servidor. Por ejemplo, si ya tiene una instancia
de Compose, agregue `-p admision-nueva` a todos los comandos y ajuste el puerto
en `.env.docker` si `8080` está ocupado. Los volúmenes nuevos contienen solo
el esquema y la institución ID `1`. El arranque no carga convocatorias,
postulantes, fotos, huellas ni archivos del entorno de desarrollo.

Abra `https://su-dominio/portal/` con una cuenta administradora de Admisión.
Para comenzar a registrar, cree la primera convocatoria en el módulo
**Procesos de admisión** del escritorio o con `POST /v2/admin/processes` usando
`X-Admin-Key`. Use el código oficial y el nombre de la convocatoria.
El endpoint de integración usa el nuevo `BIOMETRIC_LOOKUP_TOKEN`.
Los reinicios conservan la base y la carpeta de huellas en sus volúmenes.

### Portal administrativo y descarga de escritorio

El portal se sirve en `/portal/` desde la misma API. En el servidor configure
`PORTAL_TENANT_ID` con el ID interno de la institución y mantenga
`PORTAL_SECURE_COOKIE=true` para HTTPS. Use `false` únicamente en una prueba
local por HTTP. El portal autentica con la cuenta administradora de Admisión
(rol 1). Incluye el panel general por convocatoria, fichas con fotos y huellas
existentes, edición de nombres y apellidos, edición del nombre y estado de
convocatorias y auditoría de cambios administrativos.

En Windows, ejecute `Empaquetar-Escritorio.ps1` desde la raíz del repositorio.
Suba el ZIP generado a `biometric-api/distribucion/AdmisionBiometrica-win-x86.zip`
junto con la actualización del backend. La descarga se ofrece desde el portal
tras iniciar sesión. Configure `DESKTOP_API_URL` en producción con la URL
HTTPS de la API. El portal incorpora esa dirección al ZIP sin incluir credenciales.
En cada puesto Windows, instale .NET Desktop Runtime 8 x86 y el controlador del
lector compatible, extraiga el ZIP y abra `AdmisionBiometrica.exe`. El usuario
inicia sesión con su cuenta de Admisión.

## Administración (endpoints /v2/admin/*)

Los endpoints de administración requieren el header `X-Admin-Key` configurado en
la variable de entorno `ADMIN_API_KEY`.

### Crear un inquilino

```bash
curl -X POST http://localhost:8080/v2/admin/tenants \
  -H "X-Admin-Key: tu-admin-key" \
  -H "Content-Type: application/json" \
  -d '{"nombre": "Universidad XYZ", "configuracion": {"umbral": 80.0}}'
```

Respuesta:
```json
{"id": 1, "nombre": "Universidad XYZ", "api_key": "aB3xK9..."}
```

> La API key se devuelve **solo una vez**. Guárdala. El hash SHA-256 se almacena en BD.

### Listar inquilinos

```bash
curl "http://localhost:8080/v2/admin/tenants?activo=true&limit=50" \
  -H "X-Admin-Key: tu-admin-key"
```

### Ver detalle de un inquilino

```bash
curl http://localhost:8080/v2/admin/tenants/1 \
  -H "X-Admin-Key: tu-admin-key"
```

### Actualizar un inquilino

```bash
curl -X PUT http://localhost:8080/v2/admin/tenants/1 \
  -H "X-Admin-Key: tu-admin-key" \
  -H "Content-Type: application/json" \
  -d '{"nombre": "Nuevo Nombre", "configuracion": {"umbral": 60.0, "auto_validar": false}}'
```

### Desactivar un inquilino (soft delete)

```bash
curl -X DELETE http://localhost:8080/v2/admin/tenants/1 \
  -H "X-Admin-Key: tu-admin-key"
```

### Regenerar API key

```bash
curl -X POST http://localhost:8080/v2/admin/tenants/1/regenerate-key \
  -H "X-Admin-Key: tu-admin-key"
```

La key anterior deja de funcionar inmediatamente.

### Listar procesos de un inquilino

```bash
curl http://localhost:8080/v2/admin/tenants/1/processes \
  -H "X-Admin-Key: tu-admin-key"
```

### Crear un proceso

```bash
curl -X POST http://localhost:8080/v2/admin/processes \
  -H "X-Admin-Key: tu-admin-key" \
  -H "Content-Type: application/json" \
  -d '{"inquilino_id": 1, "codigo": "P2026", "nombre": "Examen 2026", "ttl_cache": 7200}'
```

### Listar todos los procesos

```bash
curl "http://localhost:8080/v2/admin/processes?inquilino_id=1&estado=activo" \
  -H "X-Admin-Key: tu-admin-key"
```

### Actualizar un proceso

```bash
curl -X PUT http://localhost:8080/v2/admin/processes/1 \
  -H "X-Admin-Key: tu-admin-key" \
  -H "Content-Type: application/json" \
  -d '{"estado": "archivado"}'
```

## Ejecutar

```bash
uvicorn app.main:app --host 0.0.0.0 --port 8000 --reload
```

Documentación interactiva: `http://localhost:8000/docs`

## Endpoints

Todos los endpoints requieren el header `X-API-Key`. Los envíos de huellas usan
`multipart/form-data` con la imagen en binario (no base64 ni JSON).

### 1. POST /v2/validate-fingerprint

Valida la consistencia de una huella contra las huellas de referencia de una persona.

```bash
curl -X POST http://localhost:8080/v2/validate-fingerprint \
  -H "X-API-Key: mi-api-key" \
  -F "persona_id=1" \
  -F "mano=derecha" \
  -F "dedo=indice" \
  -F "huella=@huella.png;type=image/png"
```

### 2. POST /v2/validate-batch

Valida un lote de huellas de una inscripción.

```bash
curl -X POST http://localhost:8080/v2/validate-batch \
  -H "X-API-Key: mi-api-key" \
  -F "persona_id=1" \
  -F "manos=derecha" -F "manos=izquierda" \
  -F "dedos=indice" -F "dedos=indice" \
  -F "huellas=@huella_der.png;type=image/png" \
  -F "huellas=@huella_izq.png;type=image/png"
```

### 3. POST /v2/enroll

Registra UNA huella de una persona y valida consistencia (se acumulan por DNI).
`proceso_id` es opcional: sin él se enrola solo al padrón.

```bash
curl -X POST http://localhost:8080/v2/enroll \
  -H "X-API-Key: mi-api-key" \
  -F "documento=12345678" \
  -F "nombres=Juan" \
  -F "apellidos=Perez" \
  -F "proceso_id=1" \
  -F "etapa=Inscripción" \
  -F "mano=derecha" \
  -F "dedo=indice" \
  -F "huella=@huella.png;type=image/png"
```

### 4. POST /v2/verify-1n

Identificación 1:N con alcance configurable. `threshold` es opcional
(por defecto el umbral del inquilino). Sin `proceso_id` busca global.

```bash
# Alcance por proceso (usa caché Redis)
curl -X POST http://localhost:8080/v2/verify-1n \
  -H "X-API-Key: mi-api-key" \
  -F "proceso_id=1" \
  -F "alcance=proceso" \
  -F "huella=@huella.png;type=image/png"

# Alcance global
curl -X POST http://localhost:8080/v2/verify-1n \
  -H "X-API-Key: mi-api-key" \
  -F "alcance=global" \
  -F "huella=@huella.png;type=image/png"
```

### 5. POST /v2/identify-with-history

Búsqueda en el histórico global de huellas. Devuelve TODAS las coincidencias
ordenadas por score.

```bash
curl -X POST http://localhost:8080/v2/identify-with-history \
  -H "X-API-Key: mi-api-key" \
  -F "huella=@huella.png;type=image/png"
```

### 6. POST /v2/verify-11

Verificación 1:1 contra una persona concreta.

```bash
curl -X POST http://localhost:8080/v2/verify-11 \
  -H "X-API-Key: mi-api-key" \
  -F "persona_id=1" \
  -F "mano=derecha" \
  -F "huella=@huella.png;type=image/png"
```

### 6b. POST /v2/compare-images

Comparación 1:1 directa entre dos imágenes de huella.

```bash
curl -X POST http://localhost:8080/v2/compare-images \
  -H "X-API-Key: mi-api-key" \
  -F "image1=@huella1.png;type=image/png" \
  -F "image2=@huella2.png;type=image/png"
```

### 6c. GET /v2/huellas/{huella_id}/imagen

Devuelve la imagen original (PNG) almacenada de una huella.

```bash
curl http://localhost:8080/v2/huellas/2/imagen \
  -H "X-API-Key: mi-api-key" --output huella.png
```

### 6d. POST /v2/persons/{persona_id}/compare-huellas

Compara una captura contra TODAS las huellas (histórico) de una persona —
equivalente a la comparación 1:N por DNI. Devuelve el detalle por huella.

```bash
curl -X POST http://localhost:8080/v2/persons/2/compare-huellas \
  -H "X-API-Key: mi-api-key" \
  -F "huella=@huella.png;type=image/png"
```

### 7. GET /v2/processes

Lista los procesos del inquilino.

```bash
curl http://localhost:8080/v2/processes \
  -H "X-API-Key: mi-api-key"
```

### 8. GET /v2/persons

Lista personas con filtros.

```bash
# Buscar por documento
curl "http://localhost:8080/v2/persons?documento=12345" \
  -H "X-API-Key: mi-api-key"

# Buscar por nombre
curl "http://localhost:8080/v2/persons?nombre=Juan&limit=10" \
  -H "X-API-Key: mi-api-key"
```

### Mapeo de procesos con la API de Admisión

El cliente de escritorio selecciona procesos por el id de la API de Admisión
(Laravel). Para que el guardado funcione, el proceso v2 debe resolverse así:

1. **Preferido**: crear el proceso v2 con `codigo` igual al `value` del Laravel
   (p.ej. `codigo="34"` para CEPREUNA 2026-II).
2. **Respaldo**: el cliente compara el `nombre` del proceso v2 (normalizado:
   mayúsculas, sin acentos/separadores) con la etiqueta del Laravel.

## Validación de consistencia

La **consistencia** responde: *¿esta huella es realmente de esta persona?*

### Cómo funciona

1. Al inscribir una persona, se extraen las plantillas y firmas de sus huellas.
2. Cada huella se compara contra **todas las huellas de referencia** existentes de esa persona.
3. Si **ninguna** comparación alcanza el umbral (`score < umbral`) → la huella es **INCONSISTENTE**.
4. Si es la primera inscripción (sin referencias previas), no se puede validar y se marca como pendiente.
5. Si `auto_validar=true` en la configuración del inquilino y la consistencia pasa, la inscripción se marca como **validada** y las huellas se guardan como referencias.

### Diferencia con identificación 1:N

| | Consistencia | Identificación 1:N |
|---|---|---|
| **Pregunta** | ¿Esta huella es de esta persona? | ¿A quién pertenece esta huella? |
| **Alcance** | Huellas de una persona | Todas las huellas del proceso/tenant |
| **Endpoint** | `/v2/validate-fingerprint` | `/v2/verify-1n` |

### Tablas de huellas

- **`huellas`**: histórico completo. Guarda TODAS las huellas de TODAS las inscripciones.
- **`huellas_referencia`**: canónica por persona/mano/dedo. Una sola huella de referencia por combinación.

## Auditoría

Toda verificación e inscripción se registra en `registro_verificaciones` con:
- timestamp, actor (nombre del inquilino), endpoint, acción
- persona_id, candidato_persona_id
- coincidencia (bool), puntaje
- alcance (proceso_id o "global")
- IP, User-Agent
- metadatos adicionales (JSON)

## Seguridad

- **API key por tenant**: hasheada con bcrypt, nunca en texto plano.
- **Rate limiting**: por inquilino + endpoint, configurable en `configuracion.limite_tasa`.
- **Validación de archivo**: tipo MIME (magic bytes) y tamaño máximo, configurable por inquilino.
- **Multi-tenant**: aislamiento completo por `inquilino_id` en todas las consultas.

## Estructura del proyecto

```
biometric-api/
  .env.example
  pyproject.toml
  alembic.ini
  alembic/
    env.py
    script.py.mako
    versions/
      001_initial.py        # Crea las 7 tablas
  app/
    main.py                  # FastAPI app, lifespan, error handlers
    config.py               # pydantic-settings
    db.py                    # Engine, Base, get_db
    models.py                # 7 modelos SQLAlchemy 2.0
    schemas.py               # Esquemas Pydantic v2
    security.py              # Hash API key, get_tenant, rate limit, validación archivo
    logging.py               # Logging estructurado JSON
    api.py                   # Router con los 8 endpoints /v2
    services/
      fingerprint.py         # Wrapper SourceAFIS/JPype (reutilizado del v1)
      consistency.py         # Validación de consistencia
      matcher.py             # 1:1, 1:N, búsqueda en histórico, pre-filtro por firma
      cache.py               # Redis: precargar/leer plantillas de proceso activo
      audit.py               # Escritura en registro_verificaciones
```
