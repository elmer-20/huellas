FROM python:3.11-slim-bookworm

ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1
WORKDIR /srv/biometric

RUN apt-get update \
    && apt-get install -y --no-install-recommends default-jre-headless ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && groupadd --system biometric \
    && useradd --system --gid biometric --home-dir /srv/biometric biometric \
    && install -d -o biometric -g biometric /srv/biometric/storage/huellas

COPY pyproject.toml ./
COPY app ./app
RUN python -m pip install --no-cache-dir .

COPY alembic.ini ./
COPY alembic ./alembic
COPY sourceafis/jars ./sourceafis/jars

USER biometric
EXPOSE 8080
CMD ["sh", "-c", "alembic upgrade head && python -m app.bootstrap_docker && exec python -m uvicorn app.main:app --host 0.0.0.0 --port 8080 --root-path \"${BIOMETRIC_ROOT_PATH:-}\""]
