"""Esquemas Pydantic v2 para validación de entrada y salida de la API."""

from datetime import datetime

from pydantic import BaseModel, Field, model_validator


# ─── Común ────────────────────────────────────────────────────────────────────

class HuellaInput(BaseModel):
    """Huella de entrada: imagen base64 o plantilla base64 pre-extraída."""
    mano: str = Field(..., description="derecha | izquierda")
    dedo: str = Field("indice", description="Nombre del dedo")
    imagen_b64: str | None = Field(None, description="Imagen de huella en base64")
    plantilla_b64: str | None = Field(None, description="Plantilla SourceAFIS en base64")

    @model_validator(mode="after")
    def _al_menos_uno(self):
        if not self.imagen_b64 and not self.plantilla_b64:
            raise ValueError("Debe proporcionar imagen_b64 o plantilla_b64")
        return self


class DetalleConsistencia(BaseModel):
    huella_referencia_id: int | None = None
    mano: str
    dedo: str
    puntaje: float
    consistente: bool


class CandidatoMatch(BaseModel):
    persona_id: int
    documento: str | None = None
    nombres: str | None = None
    apellidos: str | None = None
    metadatos: dict | None = None
    score: float
    huella_id: int | None = None
    mano: str | None = None
    etapa: str | None = None
    proceso_id: int | None = None
    fecha_creacion: datetime | None = None
    inquilino_id: int | None = None
    inquilino_nombre: str | None = None


# ─── 1. POST /v2/validate-fingerprint ────────────────────────────────────────

class ValidateFingerprintRequest(BaseModel):
    persona_id: int
    huella: HuellaInput
    proceso_id: int | None = None


class ValidateFingerprintResponse(BaseModel):
    consistente: bool
    puntaje: float
    mensaje: str
    detalles: list[DetalleConsistencia]


# ─── 2. POST /v2/validate-batch ──────────────────────────────────────────────

class ValidateBatchRequest(BaseModel):
    persona_id: int
    proceso_id: int | None = None
    huellas: list[HuellaInput] = Field(..., min_length=1)


class HuellaBatchResult(BaseModel):
    mano: str
    dedo: str
    consistente: bool
    puntaje: float


class ValidateBatchResponse(BaseModel):
    consistente: bool
    total: int
    huellas: list[HuellaBatchResult]


# ─── 3. POST /v2/enroll ──────────────────────────────────────────────────────

class EnrollRequest(BaseModel):
    documento: str
    nombres: str
    apellidos: str
    proceso_id: int
    huellas: list[HuellaInput] = Field(..., min_length=2, max_length=10)
    metadatos: dict | None = None


class HuellaEnrollResult(BaseModel):
    mano: str
    dedo: str
    huella_id: int
    estado_consistencia: str
    puntaje_consistencia: float | None


class EnrollResponse(BaseModel):
    persona_id: int
    inscripcion_id: int | None = None
    estado: str
    huellas: list[HuellaEnrollResult]


# ─── 4. POST /v2/verify-1n ───────────────────────────────────────────────────

class Verify1NRequest(BaseModel):
    huella: HuellaInput
    proceso_id: int | None = None
    alcance: str = Field("proceso", description="proceso | global")


class Verify1NResponse(BaseModel):
    matched: bool
    persona_id: int | None = None
    score: float
    candidatos: list[CandidatoMatch]


# ─── 5. POST /v2/identify-with-history ──────────────────────────────────────

class IdentifyWithHistoryRequest(BaseModel):
    huella: HuellaInput
    threshold: float | None = None


class IdentifyWithHistoryResponse(BaseModel):
    matched: bool
    total: int
    coincidencias: list[CandidatoMatch]


# ─── 6. POST /v2/verify-11 ───────────────────────────────────────────────────

class Verify11Request(BaseModel):
    persona_id: int
    huella: HuellaInput


class Verify11Response(BaseModel):
    matched: bool
    score: float


# ─── 6b. POST /v2/compare-images (1:1 entre dos imágenes) ────────────────────

class CompareImagesResponse(BaseModel):
    matched: bool
    score: float


# ─── 6c. POST /v2/persons/{id}/compare-huellas (1:N por persona) ────────────

class ComparacionHuellaOut(BaseModel):
    huella_id: int
    mano: str
    dedo: str
    etapa: str | None = None
    proceso_id: int | None = None
    es_referencia: bool
    fecha_creacion: datetime
    score: float
    coincide: bool


class CompareHuellasResponse(BaseModel):
    matched: bool
    score: float
    total: int
    comparaciones: list[ComparacionHuellaOut]


# ─── 7. GET /v2/processes ────────────────────────────────────────────────────

class ProcesoOut(BaseModel):
    id: int
    codigo: str
    nombre: str
    estado: str


# ─── 8. GET /v2/persons ──────────────────────────────────────────────────────

class PersonaOut(BaseModel):
    id: int
    documento: str
    nombres: str
    apellidos: str
    metadatos: dict | None = None
    fecha_creacion: datetime


class PersonaListResponse(BaseModel):
    total: int
    data: list[PersonaOut]


class PersonaCreate(BaseModel):
    documento: str = Field(..., min_length=1, max_length=50)
    nombres: str = ""
    apellidos: str = ""
    metadatos: dict | None = None


class PersonaUpdate(BaseModel):
    nombres: str | None = None
    apellidos: str | None = None
    metadatos: dict | None = None


class HuellaMinOut(BaseModel):
    id: int
    mano: str
    dedo: str
    etapa: str | None = None
    proceso_id: int | None = None
    estado_consistencia: str
    es_referencia: bool
    fecha_creacion: datetime


class PersonaDetalle(PersonaOut):
    huellas: list[HuellaMinOut] = []


# ─── Admin: tenants y procesos ────────────────────────────────────────────────

class TenantCreate(BaseModel):
    nombre: str = Field(..., min_length=1, max_length=200)
    activo: bool = True
    configuracion: dict | None = None


class TenantUpdate(BaseModel):
    nombre: str | None = Field(None, min_length=1, max_length=200)
    activo: bool | None = None
    configuracion: dict | None = None


class TenantOut(BaseModel):
    id: int
    nombre: str
    activo: bool
    configuracion: dict | None = None
    fecha_creacion: datetime


class TenantCreated(BaseModel):
    id: int
    nombre: str
    api_key: str  # solo se devuelve en el momento de la creación


class TenantListResponse(BaseModel):
    total: int
    data: list[TenantOut]


class ProcessAdminCreate(BaseModel):
    inquilino_id: int | None = None
    codigo: str
    nombre: str
    estado: str = "activo"
    ttl_cache: int = 3600


class ProcessAdminUpdate(BaseModel):
    nombre: str | None = None
    estado: str | None = None
    ttl_cache: int | None = None


class ProcessAdminOut(BaseModel):
    id: int
    inquilino_id: int
    codigo: str
    nombre: str
    estado: str


# ─── Sincronización offline (push batch + pull incremental) ─────────────────

class SyncEnrollmentItem(BaseModel):
    """Un enrolamiento capturado offline, proveniente de la cola outbox del cliente."""
    client_uuid: str = Field(..., min_length=8, max_length=64, description="UUID del cliente — garantiza idempotencia")
    documento: str = Field(..., min_length=1, max_length=50)
    nombres: str = ""
    apellidos: str = ""
    proceso_id: int | None = None
    etapa: str | None = None
    mano: str = Field(..., min_length=1, max_length=20)
    dedo: str = Field(..., min_length=1, max_length=50)
    imagen_b64: str = Field(..., description="Imagen de la huella (PNG/JPEG/BMP) en base64")
    bloquear: bool | None = None
    observar: bool | None = None


class SyncEnrollmentsRequest(BaseModel):
    items: list[SyncEnrollmentItem] = Field(..., min_length=1, max_length=100)
