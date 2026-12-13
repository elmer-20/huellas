CREATE TABLE alembic_version (
    version_num VARCHAR(32) NOT NULL, 
    CONSTRAINT alembic_version_pkc PRIMARY KEY (version_num)
);

-- Running upgrade  -> 001

CREATE TABLE inquilinos (
    id INTEGER NOT NULL AUTO_INCREMENT, 
    nombre VARCHAR(200) NOT NULL, 
    clave_api_hash VARCHAR(255) NOT NULL, 
    activo BOOL NOT NULL DEFAULT true, 
    configuracion JSON NOT NULL DEFAULT (JSON_OBJECT()), 
    fecha_creacion DATETIME(6) NOT NULL DEFAULT now(), 
    PRIMARY KEY (id), 
    UNIQUE (clave_api_hash)
);

CREATE TABLE personas (
    id INTEGER NOT NULL AUTO_INCREMENT, 
    inquilino_id INTEGER NOT NULL, 
    documento VARCHAR(50) NOT NULL, 
    nombres VARCHAR(200) NOT NULL, 
    apellidos VARCHAR(200) NOT NULL, 
    metadatos JSON DEFAULT (JSON_OBJECT()), 
    fecha_creacion DATETIME(6) NOT NULL DEFAULT now(), 
    PRIMARY KEY (id), 
    CONSTRAINT uq_persona_inquilino_documento UNIQUE (inquilino_id, documento), 
    FOREIGN KEY(inquilino_id) REFERENCES inquilinos (id)
);

CREATE TABLE procesos (
    id INTEGER NOT NULL AUTO_INCREMENT, 
    inquilino_id INTEGER NOT NULL, 
    codigo VARCHAR(100) NOT NULL, 
    nombre VARCHAR(200) NOT NULL, 
    estado VARCHAR(20) NOT NULL DEFAULT 'activo', 
    etapas JSON DEFAULT (JSON_OBJECT()), 
    ttl_cache INTEGER NOT NULL DEFAULT '3600', 
    PRIMARY KEY (id), 
    FOREIGN KEY(inquilino_id) REFERENCES inquilinos (id)
);

CREATE TABLE inscripciones (
    id INTEGER NOT NULL AUTO_INCREMENT, 
    inquilino_id INTEGER NOT NULL, 
    persona_id INTEGER NOT NULL, 
    proceso_id INTEGER NOT NULL, 
    estado VARCHAR(20) NOT NULL DEFAULT 'pendiente', 
    fecha_creacion DATETIME(6) NOT NULL DEFAULT now(), 
    PRIMARY KEY (id), 
    CONSTRAINT uq_inscripcion UNIQUE (inquilino_id, persona_id, proceso_id), 
    FOREIGN KEY(inquilino_id) REFERENCES inquilinos (id), 
    FOREIGN KEY(persona_id) REFERENCES personas (id), 
    FOREIGN KEY(proceso_id) REFERENCES procesos (id)
);

CREATE TABLE huellas (
    id INTEGER NOT NULL AUTO_INCREMENT, 
    inquilino_id INTEGER NOT NULL, 
    persona_id INTEGER NOT NULL, 
    inscripcion_id INTEGER, 
    proceso_id INTEGER, 
    mano VARCHAR(20) NOT NULL, 
    dedo VARCHAR(50) NOT NULL, 
    plantilla_b64 TEXT NOT NULL, 
    imagen_b64 TEXT, 
    firma TEXT NOT NULL, 
    es_referencia BOOL NOT NULL DEFAULT false, 
    estado_consistencia VARCHAR(20) NOT NULL DEFAULT 'pendiente', 
    puntaje_consistencia FLOAT, 
    fecha_creacion DATETIME(6) NOT NULL DEFAULT now(), 
    PRIMARY KEY (id), 
    FOREIGN KEY(inquilino_id) REFERENCES inquilinos (id), 
    FOREIGN KEY(persona_id) REFERENCES personas (id), 
    FOREIGN KEY(inscripcion_id) REFERENCES inscripciones (id), 
    FOREIGN KEY(proceso_id) REFERENCES procesos (id)
);

CREATE INDEX ix_huellas_inquilino_persona ON huellas (inquilino_id, persona_id);

CREATE INDEX ix_huellas_inquilino_proceso ON huellas (inquilino_id, proceso_id);

CREATE INDEX ix_huellas_es_referencia ON huellas (inquilino_id, es_referencia);

CREATE TABLE huellas_referencia (
    id INTEGER NOT NULL AUTO_INCREMENT, 
    inquilino_id INTEGER NOT NULL, 
    persona_id INTEGER NOT NULL, 
    huella_id INTEGER NOT NULL, 
    mano VARCHAR(20) NOT NULL, 
    dedo VARCHAR(50) NOT NULL, 
    plantilla_b64 TEXT NOT NULL, 
    firma TEXT NOT NULL, 
    PRIMARY KEY (id), 
    CONSTRAINT uq_huella_referencia UNIQUE (inquilino_id, persona_id, mano, dedo), 
    FOREIGN KEY(inquilino_id) REFERENCES inquilinos (id), 
    FOREIGN KEY(persona_id) REFERENCES personas (id), 
    FOREIGN KEY(huella_id) REFERENCES huellas (id)
);

CREATE TABLE registro_verificaciones (
    id INTEGER NOT NULL AUTO_INCREMENT, 
    inquilino_id INTEGER NOT NULL, 
    actor VARCHAR(200) NOT NULL, 
    endpoint VARCHAR(200) NOT NULL, 
    accion VARCHAR(100) NOT NULL, 
    persona_id INTEGER, 
    huella_entrada_id INTEGER, 
    candidato_persona_id INTEGER, 
    coincidio BOOL NOT NULL DEFAULT false, 
    puntaje FLOAT, 
    alcance VARCHAR(100) NOT NULL, 
    ip VARCHAR(100), 
    agente_usuario VARCHAR(500), 
    metadatos JSON DEFAULT (JSON_OBJECT()), 
    fecha DATETIME(6) NOT NULL DEFAULT now(), 
    PRIMARY KEY (id), 
    FOREIGN KEY(inquilino_id) REFERENCES inquilinos (id), 
    FOREIGN KEY(persona_id) REFERENCES personas (id), 
    FOREIGN KEY(huella_entrada_id) REFERENCES huellas (id), 
    FOREIGN KEY(candidato_persona_id) REFERENCES personas (id)
);

CREATE INDEX ix_verificaciones_inquilino_fecha ON registro_verificaciones (inquilino_id, fecha);

INSERT INTO alembic_version (version_num) VALUES ('001');

-- Running upgrade 001 -> 002

ALTER TABLE procesos DROP COLUMN etapas;

CREATE TABLE etapas (
    id INTEGER NOT NULL AUTO_INCREMENT, 
    inquilino_id INTEGER NOT NULL, 
    proceso_id INTEGER NOT NULL, 
    codigo VARCHAR(100) NOT NULL, 
    nombre VARCHAR(200) NOT NULL, 
    orden INTEGER NOT NULL DEFAULT '0', 
    tipo VARCHAR(20) NOT NULL DEFAULT 'enroll', 
    umbral FLOAT, 
    requiere_huellas INTEGER, 
    activo BOOL NOT NULL DEFAULT true, 
    PRIMARY KEY (id), 
    CONSTRAINT uq_etapa_proceso_codigo UNIQUE (proceso_id, codigo), 
    FOREIGN KEY(inquilino_id) REFERENCES inquilinos (id), 
    FOREIGN KEY(proceso_id) REFERENCES procesos (id)
);

CREATE INDEX ix_etapas_proceso ON etapas (proceso_id);

UPDATE alembic_version SET version_num='002' WHERE alembic_version.version_num = '001';

-- Running upgrade 002 -> 003

DROP INDEX ix_etapas_proceso ON etapas;

DROP TABLE etapas;

ALTER TABLE huellas ADD COLUMN etapa VARCHAR(100);

ALTER TABLE inscripciones ADD COLUMN etapa VARCHAR(100);

UPDATE alembic_version SET version_num='003' WHERE alembic_version.version_num = '002';

-- Running upgrade 003 -> 004

ALTER TABLE registro_verificaciones ADD COLUMN request_id VARCHAR(100);

CREATE INDEX ix_verificaciones_request_id ON registro_verificaciones (request_id);

UPDATE alembic_version SET version_num='004' WHERE alembic_version.version_num = '003';

-- Running upgrade 004 -> d5c6a7912fa1

ALTER TABLE huellas ADD COLUMN motivo_observacion VARCHAR(200);

ALTER TABLE huellas ADD COLUMN match_con_id INTEGER;

UPDATE alembic_version SET version_num='d5c6a7912fa1' WHERE alembic_version.version_num = '004';

-- Running upgrade d5c6a7912fa1 -> 006

ALTER TABLE personas ADD COLUMN fecha_actualizacion DATETIME(6) NOT NULL DEFAULT now();

ALTER TABLE procesos ADD COLUMN fecha_actualizacion DATETIME(6) NOT NULL DEFAULT now();

ALTER TABLE huellas ADD COLUMN fecha_actualizacion DATETIME(6) NOT NULL DEFAULT now();

UPDATE personas SET fecha_actualizacion = fecha_creacion;

UPDATE huellas SET fecha_actualizacion = fecha_creacion;

ALTER TABLE huellas ADD COLUMN client_uuid VARCHAR(64);

CREATE UNIQUE INDEX uq_huella_client_uuid ON huellas (inquilino_id, client_uuid);

CREATE INDEX ix_personas_fecha_act ON personas (inquilino_id, fecha_actualizacion);

CREATE INDEX ix_procesos_fecha_act ON procesos (inquilino_id, fecha_actualizacion);

CREATE INDEX ix_huellas_fecha_act ON huellas (inquilino_id, fecha_actualizacion);

UPDATE alembic_version SET version_num='006' WHERE alembic_version.version_num = 'd5c6a7912fa1';

-- Running upgrade 006 -> 007

ALTER TABLE huellas ADD COLUMN imagen_path VARCHAR(500);

ALTER TABLE huellas MODIFY plantilla_b64 LONGTEXT NOT NULL;

ALTER TABLE huellas MODIFY imagen_b64 LONGTEXT NULL;

ALTER TABLE huellas_referencia MODIFY plantilla_b64 LONGTEXT NOT NULL;

UPDATE alembic_version SET version_num='007' WHERE alembic_version.version_num = '006';

