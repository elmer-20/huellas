"""Logging estructurado en JSON."""

import json
import logging
import sys
from datetime import datetime, timezone

_EXCLUDE_EXTRA = frozenset({
    "args", "msg", "levelname", "levelno", "pathname", "filename", "module",
    "exc_info", "exc_text", "stack_info", "lineno", "funcName", "created",
    "msecs", "relativeCreated", "thread", "threadName", "processName",
    "process", "name", "taskName", "message",
})


class JsonFormatter(logging.Formatter):
    def format(self, record: logging.LogRecord) -> str:
        log = {
            "timestamp": datetime.now(timezone.utc).isoformat(),
            "level": record.levelname,
            "logger": record.name,
            "message": record.getMessage(),
        }
        if record.exc_info:
            log["exception"] = self.formatException(record.exc_info)
        for k, v in record.__dict__.items():
            if k not in _EXCLUDE_EXTRA:
                log[k] = v
        return json.dumps(log, ensure_ascii=False, default=str)


def setup_logging(level: str = "INFO"):
    """Configura el logging raíz con formato JSON."""
    handler = logging.StreamHandler(sys.stdout)
    handler.setFormatter(JsonFormatter())
    root = logging.getLogger()
    root.handlers.clear()
    root.addHandler(handler)
    root.setLevel(level)
