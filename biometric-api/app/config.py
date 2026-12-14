"""Configuración centralizada con pydantic-settings."""

from pydantic_settings import BaseSettings, SettingsConfigDict


class Settings(BaseSettings):
    model_config = SettingsConfigDict(env_file=".env", env_file_encoding="utf-8", extra="ignore")

    # Base de datos
    DATABASE_URL: str = "mysql+pymysql://root@127.0.0.1:3306/huellas_examen_local?charset=utf8mb4"

    # Redis
    REDIS_URL: str = "redis://localhost:6379/0"

    # Seguridad
    SECRET_KEY: str = "cambia-esto-en-produccion"
    ADMIN_API_KEY: str = "cambia-esto-en-produccion"
    ADMISION_USER_PATH: str = "/api/user"
    BIOMETRIC_LOOKUP_TOKEN: str = ""
    BIOMETRIC_LOOKUP_TENANT_ID: int | None = None
    BIOMETRIC_LOOKUP_ADMISSION_TOKEN: str = ""
    PORTAL_TENANT_ID: int | None = None
    PORTAL_SECURE_COOKIE: bool = True
    BIOMETRIC_DESKTOP_API_KEY: str = ""
    DESKTOP_API_URL: str = ""

    # Almacenamiento de imágenes de huellas (fuera de PG)
    STORAGE_DIR: str = "./storage/huellas"

    # SourceAFIS
    JARS_DIR: str = "../backend/jars"

    # Parámetros por defecto
    DEFAULT_MATCH_THRESHOLD: float = 40.0
    DEFAULT_DPI: int = 500
    SIGNATURE_PREFILTER_RATIO: float = 0.3
    SIGNATURE_PREFILTER_MIN: int = 100

    # Rate limiting
    RATE_LIMIT_WINDOW: int = 60

    # Logging
    LOG_LEVEL: str = "INFO"

    # CORS
    CORS_ORIGINS: str = "http://localhost:3000,http://localhost:5173"


settings = Settings()


def tenant_defaults() -> dict:
    """Valores por defecto para la configuración de un inquilino."""
    return {
        "umbral": settings.DEFAULT_MATCH_THRESHOLD,
        "dpi_defecto": settings.DEFAULT_DPI,
        "auto_validar": True,
        "max_mb_archivo": 10,
        "mimes_permitidos": ["image/jpeg", "image/png", "image/bmp", "image/webp"],
        "limite_tasa": 100,
        "bloquear_inconsistentes": False,
        "observar_inconsistentes": True,
        "incluir_observadas_en_busqueda": False,
        "una_huella_por_dedo": False,
    }


def get_tenant_config(tenant) -> dict:
    """Combina la configuración del inquilino con los valores por defecto."""
    cfg = tenant_defaults()
    if tenant.configuracion:
        cfg.update(tenant.configuracion)
    return cfg
