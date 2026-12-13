"""Aplicación FastAPI — Biometric API v2."""

import logging
import time
import uuid
from contextlib import asynccontextmanager

from fastapi import FastAPI, HTTPException, Request
from fastapi.middleware.cors import CORSMiddleware
from fastapi.responses import JSONResponse
from starlette.middleware.base import BaseHTTPMiddleware
from sqlalchemy.exc import OperationalError
from sqlalchemy.engine import make_url

from .api import router
from .exam_api import router as exam_router
from .exam_transfer import admin_router as exam_transfer_router
from .biometric_lookup import router as biometric_lookup_router
from .portal import router as portal_router
from .config import settings
from .logging import setup_logging

setup_logging(settings.LOG_LEVEL)
logger = logging.getLogger(__name__)


@asynccontextmanager
async def lifespan(app: FastAPI):
    logger.info("Biometric API v2 iniciando",
                extra={"database": make_url(settings.DATABASE_URL).render_as_string(hide_password=True)})
    yield
    logger.info("Biometric API v2 deteniéndose")


app = FastAPI(
    title="Biometric API v2",
    version="2.0.0",
    description="API biométrica multi-tenant con SourceAFIS, MySQL y Redis",
    lifespan=lifespan,
    docs_url="/docs",
    redoc_url="/redoc",
    openapi_url="/openapi.json",
    swagger_ui_parameters={
        "defaultModelsExpandDepth": -1,
        "docExpansion": "none",
        "displayRequestDuration": True,
    },
)

class RequestIdMiddleware(BaseHTTPMiddleware):
    async def dispatch(self, request: Request, call_next):
        rid = request.headers.get("X-Request-ID") or str(uuid.uuid4())
        request.state.request_id = rid
        start = time.time()
        response = await call_next(request)
        duration_ms = round((time.time() - start) * 1000, 2)
        response.headers["X-Request-ID"] = rid
        logger.info(
            "request",
            extra={
                "request_id": rid,
                "method": request.method,
                "path": request.url.path,
                "status": response.status_code,
                "duration_ms": duration_ms,
                "ip": request.client.host if request.client else None,
            },
        )
        return response


app.add_middleware(RequestIdMiddleware)

app.add_middleware(
    CORSMiddleware,
    allow_origins=[o.strip() for o in settings.CORS_ORIGINS.split(",") if o.strip()],
    allow_methods=["*"],
    allow_headers=["*"],
)


@app.exception_handler(HTTPException)
async def http_exception_handler(request: Request, exc: HTTPException):
    return JSONResponse(
        status_code=exc.status_code,
        content={"error": exc.detail, "status_code": exc.status_code},
        headers=exc.headers,
    )


@app.exception_handler(Exception)
async def generic_exception_handler(request: Request, exc: Exception):
    rid = getattr(request.state, "request_id", None)
    logger.error("Error no controlado", exc_info=exc, extra={"path": request.url.path, "request_id": rid})
    return JSONResponse(
        status_code=500,
        content={"error": "Error interno del servidor", "status_code": 500},
        headers={"X-Request-ID": rid} if rid else None,
    )


@app.exception_handler(OperationalError)
async def database_exception_handler(request: Request, exc: OperationalError):
    rid = getattr(request.state, "request_id", None)
    logger.error("Base de datos no disponible", exc_info=exc, extra={"request_id": rid})
    return JSONResponse(
        status_code=503,
        content={"error": "No se pudo acceder a MySQL. Verifique que este iniciado en Laragon y revise DATABASE_URL.", "status_code": 503},
        headers={"X-Request-ID": rid} if rid else None,
    )


app.include_router(router, tags=["Biometría"])
app.include_router(exam_router)
app.include_router(exam_transfer_router)
app.include_router(biometric_lookup_router)
app.include_router(portal_router)


@app.get("/health")
def health():
    return {"status": "ok", "version": "2.0.0"}
