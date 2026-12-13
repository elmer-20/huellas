"""Tipos compartidos por MySQL y PostgreSQL."""

from datetime import timezone

from sqlalchemy import JSON, DateTime, text
from sqlalchemy.dialects.mysql import DATETIME
from sqlalchemy.dialects.postgresql import JSONB
from sqlalchemy.types import TypeDecorator


JSON_DOCUMENT = JSON().with_variant(JSONB(), "postgresql")


def json_default(dialect_name):
    if dialect_name == "postgresql":
        return text("'{}'::jsonb")
    return text("(JSON_OBJECT())")


class UTCDateTime(TypeDecorator):
    """MySQL guarda UTC sin zona; la API siempre recibe fechas con zona UTC."""

    impl = DateTime
    cache_ok = True

    def load_dialect_impl(self, dialect):
        if dialect.name in ("mysql", "mariadb"):
            return dialect.type_descriptor(DATETIME(fsp=6))
        return dialect.type_descriptor(DateTime(timezone=True))

    def process_bind_param(self, value, dialect):
        if value is None:
            return None
        if value.tzinfo is None:
            value = value.replace(tzinfo=timezone.utc)
        value = value.astimezone(timezone.utc)
        if dialect.name in ("mysql", "mariadb"):
            return value.replace(tzinfo=None)
        return value

    def process_result_value(self, value, dialect):
        if value is None:
            return None
        if value.tzinfo is None:
            return value.replace(tzinfo=timezone.utc)
        return value.astimezone(timezone.utc)
