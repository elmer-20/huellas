using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace AdmisionBiometrica.Services;

/// <summary>Persistencia local offline con SQLite para la app de escritorio.</summary>
public class SqliteService : IDisposable
{
    private readonly string _dbPath;
    private SqliteConnection _conn;

    public SqliteService(string? dbPath = null)
    {
        var dir = DesktopStorage.ProfileDirectory;
        Directory.CreateDirectory(dir);
        _dbPath = dbPath ?? Path.Combine(dir, "admision.db");
        _conn = new SqliteConnection($"Data Source={_dbPath}");
        _conn.Open();
        try
        {
            using var w = _conn.CreateCommand(); w.CommandText = "PRAGMA journal_mode=WAL;"; w.ExecuteNonQuery();
            using var b = _conn.CreateCommand(); b.CommandText = "PRAGMA busy_timeout=5000;"; b.ExecuteNonQuery();
        } catch { }
        Init();
    }

    // Tenant actual (aislado): una DB puede tener varios tenants si se comparte PC, filtramos siempre por tenant_id
    private static string TENANT_KEY => DesktopStorage.TenantKey;

    private void Init()
    {
        var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS procesos (id INTEGER PRIMARY KEY, tenant_key TEXT, codigo TEXT, nombre TEXT, estado TEXT, sync_state TEXT DEFAULT 'pending', sync_op TEXT DEFAULT 'insert', updated_at TEXT, deleted_at TEXT);
            CREATE TABLE IF NOT EXISTS postulantes (documento TEXT PRIMARY KEY, tenant_key TEXT, nombres TEXT, apellidos TEXT, proceso_id INTEGER, foto_path TEXT, updated_at TEXT, sync_state TEXT DEFAULT 'pending', sync_op TEXT DEFAULT 'insert', deleted_at TEXT);
            CREATE TABLE IF NOT EXISTS huellas (id INTEGER PRIMARY KEY AUTOINCREMENT, tenant_key TEXT, documento TEXT, proceso_id INTEGER, etapa TEXT, mano TEXT, dedo TEXT, estado TEXT, imagen_path TEXT, plantilla_b64 TEXT, firma TEXT, created_at TEXT, sync_state TEXT DEFAULT 'pending', sync_op TEXT DEFAULT 'insert', updated_at TEXT, deleted_at TEXT);
            CREATE TABLE IF NOT EXISTS auditoria_local (id INTEGER PRIMARY KEY AUTOINCREMENT, tenant_key TEXT, accion TEXT, documento TEXT, detalle TEXT, fecha TEXT);
            CREATE TABLE IF NOT EXISTS postulantes_inscripcion (
                tenant_key TEXT NOT NULL, proceso_id INTEGER NOT NULL, documento TEXT NOT NULL,
                confirmado INTEGER NOT NULL, consultado_en TEXT NOT NULL, nombre TEXT, estado TEXT,
                PRIMARY KEY (tenant_key, proceso_id, documento)
            );
            CREATE TABLE IF NOT EXISTS examen_capturas_locales (
                tenant_key TEXT NOT NULL, proceso_id INTEGER NOT NULL, documento TEXT NOT NULL,
                asistencia_id INTEGER NOT NULL, mano TEXT NOT NULL, dedo TEXT NOT NULL,
                fecha TEXT NOT NULL, condicion TEXT NOT NULL, captura BLOB NOT NULL, control_id TEXT,
                PRIMARY KEY (tenant_key, proceso_id, documento)
            );
            CREATE TABLE IF NOT EXISTS examen_asistencia_pendiente (
                id TEXT PRIMARY KEY, tenant_key TEXT NOT NULL, operador TEXT NOT NULL,
                proceso_id INTEGER NOT NULL, documento TEXT NOT NULL, fecha TEXT NOT NULL, captura BLOB NOT NULL
            );
        ";
        cmd.ExecuteNonQuery();
        foreach (var column in new[] { "nombre", "estado", "programa", "modalidad", "area", "sexo" })
        {
            using var migration = _conn.CreateCommand();
            migration.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('postulantes_inscripcion') WHERE name='{column}'";
            if (Convert.ToInt64(migration.ExecuteScalar()) != 0) continue;
            migration.CommandText = $"ALTER TABLE postulantes_inscripcion ADD COLUMN {column} TEXT";
            migration.ExecuteNonQuery();
        }
        using (var migration = _conn.CreateCommand())
        {
            migration.CommandText = "SELECT COUNT(*) FROM pragma_table_info('examen_capturas_locales') WHERE name='control_id'";
            if (Convert.ToInt64(migration.ExecuteScalar()) == 0)
            {
                migration.CommandText = "ALTER TABLE examen_capturas_locales ADD COLUMN control_id TEXT";
                migration.ExecuteNonQuery();
            }
        }
        // DIRTY FLAG POR FILA: columnas que pueden faltar en DBs viejas
        // (huellas.sync_state ya existía; sync_op/updated_at/deleted_at son nuevas)
        foreach (var t in new[]{"huellas","postulantes","procesos"})
        {
            try { var a=_conn.CreateCommand(); a.CommandText=$"ALTER TABLE {t} ADD COLUMN sync_state TEXT DEFAULT 'pending'"; a.ExecuteNonQuery(); } catch {}
            try { var a=_conn.CreateCommand(); a.CommandText=$"ALTER TABLE {t} ADD COLUMN sync_op TEXT DEFAULT 'insert'"; a.ExecuteNonQuery(); } catch {}
            try { var a=_conn.CreateCommand(); a.CommandText=$"ALTER TABLE {t} ADD COLUMN updated_at TEXT"; a.ExecuteNonQuery(); } catch {}
            try { var a=_conn.CreateCommand(); a.CommandText=$"ALTER TABLE {t} ADD COLUMN deleted_at TEXT"; a.ExecuteNonQuery(); } catch {}
        }
        // Triggers DIRTY FLAG: cualquier UPDATE que cambie datos en una fila 'synced'
        // la marca pendiente automáticamente (el código no tiene que acordarse).
        // Solo dispara si cambió alguna columna de datos (IS DISTINCT FROM): los
        // writes del propio sync (que re-escriben lo mismo) no ensucian.
        var dirtyCols = new System.Collections.Generic.Dictionary<string,string>
        {
            ["huellas"] = "documento,proceso_id,etapa,mano,dedo,estado,imagen_path,plantilla_b64,firma",
            ["postulantes"] = "nombres,apellidos,proceso_id,foto_path",
            ["procesos"] = "codigo,nombre,estado",
        };
        foreach (var (tabla, clave) in new[]{("huellas","id"),("postulantes","documento"),("procesos","id")})
        {
            var conds = string.Join(" OR ", dirtyCols[tabla].Split(',').Select(c => $"OLD.{c} IS DISTINCT FROM NEW.{c}"));
            try
            {
                var trg = _conn.CreateCommand();
                trg.CommandText = $"CREATE TRIGGER IF NOT EXISTS trg_{tabla}_dirty AFTER UPDATE ON {tabla} WHEN OLD.sync_state = 'synced' AND NEW.sync_state = OLD.sync_state AND NEW.deleted_at IS NULL AND ({conds}) BEGIN UPDATE {tabla} SET sync_state = 'pending', sync_op = 'update', updated_at = datetime('now') WHERE {clave} = NEW.{clave}; END;";
                trg.ExecuteNonQuery();
            } catch { }
            try
            {
                var trg2 = _conn.CreateCommand();
                trg2.CommandText = $"CREATE TRIGGER IF NOT EXISTS trg_{tabla}_softdel AFTER UPDATE OF deleted_at ON {tabla} WHEN NEW.deleted_at IS NOT NULL AND OLD.deleted_at IS NULL BEGIN UPDATE {tabla} SET sync_state = 'pending', sync_op = 'delete', updated_at = datetime('now') WHERE {clave} = NEW.{clave}; END;";
                trg2.ExecuteNonQuery();
            } catch { }
        }
        // Migración suave: agregar columna tenant_key si falta (DB vieja)
        foreach (var t in new[]{"procesos","postulantes","huellas","auditoria_local"})
        {
            try { var c2=_conn.CreateCommand(); c2.CommandText=$"ALTER TABLE {t} ADD COLUMN tenant_key TEXT"; c2.ExecuteNonQuery(); } catch {}
            try { var c3=_conn.CreateCommand(); c3.CommandText=$"UPDATE {t} SET tenant_key=$tenant WHERE tenant_key IS NULL"; c3.Parameters.AddWithValue("$tenant", TENANT_KEY); c3.ExecuteNonQuery(); } catch {}
        }
        try { var cc=_conn.CreateCommand(); cc.CommandText="ALTER TABLE huellas ADD COLUMN plantilla_b64 TEXT"; cc.ExecuteNonQuery(); } catch {}
        try { var cc2=_conn.CreateCommand(); cc2.CommandText="ALTER TABLE huellas ADD COLUMN firma TEXT"; cc2.ExecuteNonQuery(); } catch {}
        try { var cc3=_conn.CreateCommand(); cc3.CommandText="ALTER TABLE huellas ADD COLUMN sync_state TEXT"; cc3.ExecuteNonQuery(); } catch {}
        try { var cc4=_conn.CreateCommand(); cc4.CommandText="ALTER TABLE huellas ADD COLUMN client_uuid TEXT"; cc4.ExecuteNonQuery(); } catch {}
        // Outbox + schema_version (Fase 2)
        var init2 = _conn.CreateCommand();
        init2.CommandText = @"
            CREATE TABLE IF NOT EXISTS outbox (id INTEGER PRIMARY KEY AUTOINCREMENT, client_uuid TEXT UNIQUE, tenant_key TEXT, documento TEXT, proceso_id INTEGER, etapa TEXT, mano TEXT, dedo TEXT, imagen_b64 TEXT, plantilla_b64 TEXT, firma TEXT, created_at TEXT, attempts INTEGER DEFAULT 0, last_error TEXT, estado TEXT DEFAULT 'pending');
            CREATE TABLE IF NOT EXISTS schema_version (version INTEGER PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS sync_state (id INTEGER PRIMARY KEY, cursor TEXT);
        ";
        init2.ExecuteNonQuery();
        // Backfill dirty-flag: filas viejas sin sync_state → synced (las pendientes se marcan aparte).
        // Idempotente: solo toca NULL/''.
        try { var b=_conn.CreateCommand(); b.CommandText="UPDATE huellas SET sync_state='pending', sync_op='insert' WHERE estado='pendiente_sync' AND (sync_state IS NULL OR sync_state='')"; b.ExecuteNonQuery(); } catch {}
        try { var b=_conn.CreateCommand(); b.CommandText="UPDATE huellas SET sync_state='synced' WHERE (sync_state IS NULL OR sync_state='')"; b.ExecuteNonQuery(); } catch {}
        try { var b=_conn.CreateCommand(); b.CommandText="UPDATE postulantes SET sync_state='synced', sync_op='insert' WHERE sync_state IS NULL OR sync_state=''"; b.ExecuteNonQuery(); } catch {}
        try { var b=_conn.CreateCommand(); b.CommandText="UPDATE procesos SET sync_state='synced', sync_op='insert' WHERE sync_state IS NULL OR sync_state=''"; b.ExecuteNonQuery(); } catch {}
        // Migrar pendiente_sync existente → outbox (una sola vez: schema_version 3).
        // Antes se re-ejecutaba en cada arranque y releía todas las plantillas (minutos).
        try
        {
            int verActual = 0;
            try { using var vc = _conn.CreateCommand(); vc.CommandText = "SELECT MAX(version) FROM schema_version"; var vv = vc.ExecuteScalar(); verActual = vv == null || vv == DBNull.Value ? 0 : Convert.ToInt32(vv); } catch { }
            if (verActual < 3)
            {
                var mig = _conn.CreateCommand();
                mig.CommandText = "SELECT id, documento, proceso_id, etapa, mano, dedo, created_at FROM huellas WHERE estado='pendiente_sync' AND (sync_state IS NULL OR sync_state='') AND tenant_key=$tk";
                mig.Parameters.AddWithValue("$tk", TENANT_KEY);
                using var r = mig.ExecuteReader();
                var toInsert = new System.Collections.Generic.List<Dictionary<string,object?>>();
                while (r.Read()) toInsert.Add(new Dictionary<string,object?>{ ["id"]=r["id"], ["documento"]=r["documento"], ["proceso_id"]=r["proceso_id"], ["etapa"]=r["etapa"], ["mano"]=r["mano"], ["dedo"]=r["dedo"], ["created_at"]=r["created_at"] });
                r.Close();
                foreach (var h in toInsert)
                {
                    string uuid = Guid.NewGuid().ToString();
                    using var ins = _conn.CreateCommand();
                    ins.CommandText = "INSERT OR IGNORE INTO outbox(client_uuid, tenant_key, documento, proceso_id, etapa, mano, dedo, created_at, estado) VALUES($u,$tk,$d,$p,$e,$m,$de,$c,'pending')";
                    ins.Parameters.AddWithValue("$u", uuid); ins.Parameters.AddWithValue("$tk", TENANT_KEY); ins.Parameters.AddWithValue("$d", h["documento"]); ins.Parameters.AddWithValue("$p", h["proceso_id"]); ins.Parameters.AddWithValue("$e", h["etapa"]); ins.Parameters.AddWithValue("$m", h["mano"]); ins.Parameters.AddWithValue("$de", h["dedo"]); ins.Parameters.AddWithValue("$c", h["created_at"]);
                    ins.ExecuteNonQuery();
                    using var upd = _conn.CreateCommand(); upd.CommandText = "UPDATE huellas SET sync_state='pending', client_uuid=$u WHERE id=$id"; upd.Parameters.AddWithValue("$u", uuid); upd.Parameters.AddWithValue("$id", h["id"]); upd.ExecuteNonQuery();
                }
                using var ver = _conn.CreateCommand(); ver.CommandText = "INSERT OR IGNORE INTO schema_version(version) VALUES(3)"; ver.ExecuteNonQuery();
            }
        } catch {}
    }

    public async Task SaveExamCaptureAsync(int processId, string dni, int attendanceId,
        string hand, string finger, string date, string condition, byte[] capture, string? controlId = null)
    {
        await using var connection = new SqliteConnection(_conn.ConnectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO examen_capturas_locales
                (tenant_key, proceso_id, documento, asistencia_id, mano, dedo, fecha, condicion, captura, control_id)
            VALUES ($tenant, $process, $dni, $attendance, $hand, $finger, $date, $condition, $capture, $control)
            ON CONFLICT (tenant_key, proceso_id, documento) DO UPDATE SET
                asistencia_id = excluded.asistencia_id, mano = excluded.mano, dedo = excluded.dedo,
                fecha = excluded.fecha, condicion = excluded.condicion, captura = excluded.captura,
                control_id = excluded.control_id
            """;
        cmd.Parameters.AddWithValue("$tenant", TENANT_KEY);
        cmd.Parameters.AddWithValue("$process", processId);
        cmd.Parameters.AddWithValue("$dni", dni);
        cmd.Parameters.AddWithValue("$attendance", attendanceId);
        cmd.Parameters.AddWithValue("$hand", hand);
        cmd.Parameters.AddWithValue("$finger", finger);
        cmd.Parameters.AddWithValue("$date", date);
        cmd.Parameters.AddWithValue("$condition", condition);
        cmd.Parameters.AddWithValue("$capture", LocalCrypto.EncryptBytes(capture));
        cmd.Parameters.AddWithValue("$control", (object?)controlId ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<Dictionary<string, string>> GetExamCaptureVersionsAsync(int processId)
    {
        await using var connection = new SqliteConnection(_conn.ConnectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT documento, control_id FROM examen_capturas_locales WHERE tenant_key=$tenant AND proceso_id=$process AND control_id IS NOT NULL";
        cmd.Parameters.AddWithValue("$tenant", TENANT_KEY);
        cmd.Parameters.AddWithValue("$process", processId);
        await using var reader = await cmd.ExecuteReaderAsync();
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
            versions.Add(reader.GetString(0), reader.GetString(1));
        return versions;
    }

    public sealed record PendingExamAttendance(string Id, string Operator, int ProcessId, string Dni,
        string Date, byte[] Capture, long Sequence = 0);

    public async Task EnqueueExamAttendanceAsync(PendingExamAttendance pending)
    {
        await using var connection = new SqliteConnection(_conn.ConnectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO examen_asistencia_pendiente (id, tenant_key, operador, proceso_id, documento, fecha, captura)
            VALUES ($id, $tenant, $operator, $process, $dni, $date, $capture)
            """;
        cmd.Parameters.AddWithValue("$id", pending.Id);
        cmd.Parameters.AddWithValue("$tenant", TENANT_KEY);
        cmd.Parameters.AddWithValue("$operator", pending.Operator);
        cmd.Parameters.AddWithValue("$process", pending.ProcessId);
        cmd.Parameters.AddWithValue("$dni", pending.Dni);
        cmd.Parameters.AddWithValue("$date", pending.Date);
        cmd.Parameters.AddWithValue("$capture", LocalCrypto.EncryptBytes(pending.Capture));
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<PendingExamAttendance?> GetNextExamAttendanceAsync(string operatorEmail, int processId, long after)
    {
        await using var connection = new SqliteConnection(_conn.ConnectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, documento, fecha, captura, rowid FROM examen_asistencia_pendiente
            WHERE tenant_key = $tenant AND operador = $operator AND proceso_id = $process AND rowid > $after
            ORDER BY rowid LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$tenant", TENANT_KEY);
        cmd.Parameters.AddWithValue("$operator", operatorEmail);
        cmd.Parameters.AddWithValue("$process", processId);
        cmd.Parameters.AddWithValue("$after", after);
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync()
            ? new PendingExamAttendance(reader.GetString(0), operatorEmail, processId, reader.GetString(1),
                reader.GetString(2), LocalCrypto.DecryptBytes((byte[])reader.GetValue(3)), reader.GetInt64(4))
            : null;
    }

    public async Task RemovePendingExamAttendanceAsync(PendingExamAttendance pending)
    {
        await using var connection = new SqliteConnection(_conn.ConnectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM examen_asistencia_pendiente WHERE id=$id AND tenant_key=$tenant AND operador=$operator";
        cmd.Parameters.AddWithValue("$id", pending.Id);
        cmd.Parameters.AddWithValue("$tenant", TENANT_KEY);
        cmd.Parameters.AddWithValue("$operator", pending.Operator);
        await cmd.ExecuteNonQueryAsync();
    }

    public string DbPath => _dbPath;

    public async Task<List<Dictionary<string,object?>>> GetProcesosAsync()
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "SELECT id, codigo, nombre, estado FROM procesos WHERE tenant_key=$tk AND deleted_at IS NULL ORDER BY codigo DESC";
        c.Parameters.AddWithValue("$tk", TENANT_KEY);
        using var r = await c.ExecuteReaderAsync();
        var list = new List<Dictionary<string,object?>>();
        while (await r.ReadAsync())
            list.Add(new Dictionary<string,object?>{ ["id"]=r["id"], ["codigo"]=r["codigo"], ["nombre"]=r["nombre"], ["estado"]=r["estado"] });
        return list;
    }

    public async Task UpsertProcesoAsync(int id, string codigo, string nombre, string estado, bool fromServer=false)
    {
        await NormalizeProcessIdsAsync();
        using var c = _conn.CreateCommand();
        c.CommandText = "INSERT INTO procesos(id,tenant_key,codigo,nombre,estado,sync_state,sync_op,updated_at) VALUES($id,$tk,$c,$n,$e,$ss,'insert',$u) ON CONFLICT(id) DO UPDATE SET codigo=$c, nombre=$n, estado=$e, tenant_key=$tk, sync_state=$ss, updated_at=$u";
        var ss = fromServer ? "synced" : "pending";
        c.Parameters.AddWithValue("$id", id); c.Parameters.AddWithValue("$tk", TENANT_KEY); c.Parameters.AddWithValue("$c", codigo); c.Parameters.AddWithValue("$n", nombre); c.Parameters.AddWithValue("$e", estado); c.Parameters.AddWithValue("$ss", ss); c.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("o"));
        await c.ExecuteNonQueryAsync();
    }

    public async Task NormalizeProcessIdsAsync()
    {
        var candidates = new List<(int OldId, int NewId)>();
        var occupiedIds = new HashSet<int>();
        using (var read = _conn.CreateCommand())
        {
            // id es PRIMARY KEY global en SQLite. Registrar todos los IDs evita
            // colisionar con otro proceso que ya use el código canónico.
            read.CommandText = "SELECT id, codigo, tenant_key FROM procesos";
            using var rows = await read.ExecuteReaderAsync();
            while (await rows.ReadAsync())
            {
                var oldId = Convert.ToInt32(rows["id"]);
                occupiedIds.Add(oldId);
                if (!string.Equals(Convert.ToString(rows["tenant_key"]), TENANT_KEY, StringComparison.Ordinal))
                    continue;
                var code = Convert.ToString(rows["codigo"]);
                if (int.TryParse(code, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var canonicalId)
                    && canonicalId > 0 && oldId != canonicalId)
                    candidates.Add((oldId, canonicalId));
            }
        }

        // Si el destino ya existe, conservar la fila antigua y sus referencias.
        // Si varias filas reclaman el mismo destino, solo migrar una en esta pasada.
        // Así evitamos SQLITE_CONSTRAINT_PRIMARYKEY y una migración destructiva.
        var mappings = new List<(int OldId, int NewId)>();
        foreach (var candidate in candidates)
            if (occupiedIds.Add(candidate.NewId)) mappings.Add(candidate);

        if (mappings.Count == 0) return;

        using var transaction = _conn.BeginTransaction();
        var tables = new[] { "postulantes", "huellas", "postulantes_inscripcion",
            "examen_capturas_locales", "examen_asistencia_pendiente", "outbox" };
        for (var index = 0; index < mappings.Count; index++)
        {
            var mapping = mappings[index];
            var temporaryId = int.MinValue + index;
            using var move = _conn.CreateCommand();
            move.Transaction = transaction;
            move.CommandText = "UPDATE procesos SET id=$tmp WHERE id=$old AND tenant_key=$tk;";
            move.Parameters.AddWithValue("$tmp", temporaryId);
            move.Parameters.AddWithValue("$old", mapping.OldId);
            move.Parameters.AddWithValue("$tk", TENANT_KEY);
            await move.ExecuteNonQueryAsync();
            foreach (var table in tables)
            {
                using var child = _conn.CreateCommand();
                child.Transaction = transaction;
                child.CommandText = $"UPDATE {table} SET proceso_id=$tmp WHERE proceso_id=$old AND tenant_key=$tk";
                child.Parameters.AddWithValue("$tmp", temporaryId);
                child.Parameters.AddWithValue("$old", mapping.OldId);
                child.Parameters.AddWithValue("$tk", TENANT_KEY);
                await child.ExecuteNonQueryAsync();
            }
        }
        for (var index = 0; index < mappings.Count; index++)
        {
            var mapping = mappings[index];
            var temporaryId = int.MinValue + index;
            using var move = _conn.CreateCommand();
            move.Transaction = transaction;
            move.CommandText = "UPDATE procesos SET id=$new WHERE id=$tmp AND tenant_key=$tk;";
            move.Parameters.AddWithValue("$new", mapping.NewId);
            move.Parameters.AddWithValue("$tmp", temporaryId);
            move.Parameters.AddWithValue("$tk", TENANT_KEY);
            await move.ExecuteNonQueryAsync();
            foreach (var table in tables)
            {
                using var child = _conn.CreateCommand();
                child.Transaction = transaction;
                child.CommandText = $"UPDATE {table} SET proceso_id=$new WHERE proceso_id=$tmp AND tenant_key=$tk";
                child.Parameters.AddWithValue("$new", mapping.NewId);
                child.Parameters.AddWithValue("$tmp", temporaryId);
                child.Parameters.AddWithValue("$tk", TENANT_KEY);
                await child.ExecuteNonQueryAsync();
            }
        }
        transaction.Commit();
    }

    public async Task UpsertPostulanteAsync(string doc, string nom, string ape, int procId, string? fotoPath=null, bool fromServer=false)
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "INSERT INTO postulantes(documento,tenant_key,nombres,apellidos,proceso_id,foto_path,updated_at,sync_state,sync_op) VALUES($d,$tk,$n,$a,$p,$f,$u,$ss,'insert') ON CONFLICT(documento) DO UPDATE SET nombres=$n, apellidos=$a, proceso_id=$p, foto_path=COALESCE($f,foto_path), updated_at=$u, tenant_key=$tk, sync_state=$ss";
        var ss = fromServer ? "synced" : "pending";
        c.Parameters.AddWithValue("$d", doc); c.Parameters.AddWithValue("$tk", TENANT_KEY); c.Parameters.AddWithValue("$n", nom); c.Parameters.AddWithValue("$a", ape); c.Parameters.AddWithValue("$p", procId); c.Parameters.AddWithValue("$f", (object?)fotoPath ?? DBNull.Value); c.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("o")); c.Parameters.AddWithValue("$ss", ss);
        await c.ExecuteNonQueryAsync();
    }

    public async Task AddHuellaAsync(string doc, int procId, string etapa, string mano, string dedo, string estado, string? imgPath, string? plantillaB64=null, string? firma=null, string syncState="pending")
    {
        string? encTpl = string.IsNullOrEmpty(plantillaB64) ? null : LocalCrypto.Encrypt(plantillaB64);
        var ahora = DateTime.UtcNow.ToString("o");
        using var c = _conn.CreateCommand();
        c.CommandText = "INSERT INTO huellas(tenant_key,documento,proceso_id,etapa,mano,dedo,estado,imagen_path,plantilla_b64,firma,created_at,sync_state,sync_op,updated_at) VALUES($tk,$d,$p,$e,$m,$de,$es,$ip,$pl,$f,$c,$ss,'insert',$u)";
        c.Parameters.AddWithValue("$tk", TENANT_KEY); c.Parameters.AddWithValue("$d", doc); c.Parameters.AddWithValue("$p", procId); c.Parameters.AddWithValue("$e", etapa); c.Parameters.AddWithValue("$m", mano); c.Parameters.AddWithValue("$de", dedo); c.Parameters.AddWithValue("$es", estado); c.Parameters.AddWithValue("$ip", (object?)imgPath ?? DBNull.Value); c.Parameters.AddWithValue("$pl", (object?)encTpl ?? DBNull.Value); c.Parameters.AddWithValue("$f", (object?)firma ?? DBNull.Value); c.Parameters.AddWithValue("$c", ahora); c.Parameters.AddWithValue("$ss", syncState); c.Parameters.AddWithValue("$u", ahora);
        await c.ExecuteNonQueryAsync();
    }

    public async Task MarkHuellaSyncedAsync(string doc, int procId, string etapa, string mano, string dedo)
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "UPDATE huellas SET sync_state='synced', sync_op='insert', updated_at=$u WHERE tenant_key=$tk AND documento=$d AND proceso_id=$p AND etapa=$e AND mano=$m AND dedo=$de AND sync_state='pending'";
        c.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("o")); c.Parameters.AddWithValue("$tk", TENANT_KEY); c.Parameters.AddWithValue("$d", doc); c.Parameters.AddWithValue("$p", procId); c.Parameters.AddWithValue("$e", etapa); c.Parameters.AddWithValue("$m", mano); c.Parameters.AddWithValue("$de", dedo);
        await c.ExecuteNonQueryAsync();
    }

    public async Task<List<Dictionary<string,object?>>> GetHuellasAsync(string doc, string mano, string dedo)
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "SELECT plantilla_b64, firma, estado, imagen_path FROM huellas WHERE tenant_key=$tk AND documento=$d AND mano=$m AND dedo=$de AND deleted_at IS NULL";
        c.Parameters.AddWithValue("$tk", TENANT_KEY); c.Parameters.AddWithValue("$d", doc); c.Parameters.AddWithValue("$m", mano); c.Parameters.AddWithValue("$de", dedo);
        using var r = await c.ExecuteReaderAsync();
        var list = new List<Dictionary<string,object?>>();
        while (await r.ReadAsync())
        {
            string enc = r["plantilla_b64"]?.ToString() ?? "";
            string dec = string.IsNullOrEmpty(enc) ? "" : LocalCrypto.Decrypt(enc);
            list.Add(new Dictionary<string,object?>{ ["plantilla_b64"]=dec, ["firma"]=r["firma"], ["estado"]=r["estado"], ["imagen_path"]=r["imagen_path"] });
        }
        return list;
    }

    public async Task GuardarConsultaInscritosAsync(int proceso, string[] documentos, Dictionary<string, DatosInscripcion> resultados)
    {
        using var transaction = _conn.BeginTransaction();
        using var command = _conn.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO postulantes_inscripcion (tenant_key, proceso_id, documento, confirmado, consultado_en, nombre, estado, programa, modalidad, area, sexo)
            VALUES ($tenant, $proceso, $documento, $confirmado, $fecha, $nombre, $estado, $programa, $modalidad, $area, $sexo)
            ON CONFLICT (tenant_key, proceso_id, documento) DO UPDATE SET
                confirmado=excluded.confirmado, consultado_en=excluded.consultado_en,
                nombre=excluded.nombre, estado=excluded.estado, programa=excluded.programa,
                modalidad=excluded.modalidad, area=excluded.area, sexo=excluded.sexo
            """;
        command.Parameters.AddWithValue("$tenant", TENANT_KEY);
        command.Parameters.AddWithValue("$proceso", proceso);
        command.Parameters.AddWithValue("$fecha", DateTime.UtcNow.ToString("O"));
        var documento = command.Parameters.Add("$documento", SqliteType.Text);
        var confirmado = command.Parameters.Add("$confirmado", SqliteType.Integer);
        var nombre = command.Parameters.Add("$nombre", SqliteType.Text);
        var estado = command.Parameters.Add("$estado", SqliteType.Text);
        var programa = command.Parameters.Add("$programa", SqliteType.Text);
        var modalidad = command.Parameters.Add("$modalidad", SqliteType.Text);
        var area = command.Parameters.Add("$area", SqliteType.Text);
        var sexo = command.Parameters.Add("$sexo", SqliteType.Text);
        foreach (var dni in documentos)
        {
            documento.Value = dni;
            resultados.TryGetValue(dni, out var resultado);
            confirmado.Value = resultado?.Confirmada == true ? 1 : 0;
            nombre.Value = (object?)resultado?.Nombre ?? DBNull.Value;
            estado.Value = (object?)resultado?.Estado ?? DBNull.Value;
            programa.Value = (object?)resultado?.Programa ?? DBNull.Value;
            modalidad.Value = (object?)resultado?.Modalidad ?? DBNull.Value;
            area.Value = (object?)resultado?.Area ?? DBNull.Value;
            sexo.Value = (object?)resultado?.Sexo ?? DBNull.Value;
            await command.ExecuteNonQueryAsync();
        }
        transaction.Commit();
    }

    public async Task<Dictionary<string, DatosInscripcion>> GetEstadosInscripcionAsync(int proceso, string? documento = null)
    {
        using var command = _conn.CreateCommand();
        command.CommandText = """
            SELECT documento, nombre, estado, programa, modalidad, area, sexo FROM postulantes_inscripcion
            WHERE tenant_key=$tenant AND proceso_id=$proceso
            """;
        command.Parameters.AddWithValue("$tenant", TENANT_KEY);
        command.Parameters.AddWithValue("$proceso", proceso);
        if (documento != null)
        {
            command.CommandText += " AND documento=$documento";
            command.Parameters.AddWithValue("$documento", documento);
        }
        using var reader = await command.ExecuteReaderAsync();
        var estados = new Dictionary<string, DatosInscripcion>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
            estados.Add(reader.GetString(0), new DatosInscripcion(
                reader.IsDBNull(1) ? "" : reader.GetString(1),
                reader.IsDBNull(2) ? "" : reader.GetString(2),
                reader.IsDBNull(3) ? "" : reader.GetString(3),
                reader.IsDBNull(4) ? "" : reader.GetString(4),
                reader.IsDBNull(5) ? "" : reader.GetString(5),
                reader.IsDBNull(6) ? "" : reader.GetString(6)));
        return estados;
    }

    public async Task<List<Dictionary<string,object?>>> GetPostulantesAsync(int procId=0)
    {
        using var c = _conn.CreateCommand();
        // La sincronización guarda fichas globales (proceso 0); las huellas
        // conservan la pertenencia a cada proceso, incluso para una misma persona.
        c.CommandText = procId==0
            ? "SELECT * FROM postulantes WHERE tenant_key=$tk AND deleted_at IS NULL ORDER BY updated_at DESC"
            : @"SELECT p.* FROM postulantes p
                WHERE p.tenant_key=$tk AND p.deleted_at IS NULL
                  AND (p.proceso_id=$p OR EXISTS (
                      SELECT 1 FROM huellas h
                      WHERE h.tenant_key=p.tenant_key AND h.documento=p.documento
                        AND h.proceso_id=$p AND h.deleted_at IS NULL))
                ORDER BY p.updated_at DESC";
        c.Parameters.AddWithValue("$tk", TENANT_KEY);
        if (procId!=0) c.Parameters.AddWithValue("$p", procId);
        using var r = await c.ExecuteReaderAsync();
        var list = new List<Dictionary<string,object?>>();
        while (await r.ReadAsync())
            list.Add(new Dictionary<string,object?>{ ["documento"]=r["documento"], ["nombres"]=r["nombres"], ["apellidos"]=r["apellidos"], ["proceso_id"]=r["proceso_id"], ["foto_path"]=r["foto_path"], ["sync_state"]=r["sync_state"] });
        return list;
    }

    public async Task<HashSet<string>> GetDocumentosConHuellasAsync(int procesoId, bool soloPendientes = false)
    {
        using var command = _conn.CreateCommand();
        command.CommandText = "SELECT DISTINCT documento FROM huellas WHERE tenant_key=$tenant AND proceso_id=$process AND deleted_at IS NULL";
        if (soloPendientes) command.CommandText += " AND COALESCE(sync_state,'pending') <> 'synced'";
        command.Parameters.AddWithValue("$tenant", TENANT_KEY);
        command.Parameters.AddWithValue("$process", procesoId);
        using var reader = await command.ExecuteReaderAsync();
        var documents = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync()) documents.Add(reader.GetString(0));
        return documents;
    }

    public async Task<List<Dictionary<string,object?>>> GetAllHuellasAsync()
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "SELECT id, documento, mano, dedo, proceso_id, etapa, plantilla_b64, firma, imagen_path FROM huellas WHERE tenant_key=$tk AND deleted_at IS NULL";
        c.Parameters.AddWithValue("$tk", TENANT_KEY);
        using var r = await c.ExecuteReaderAsync();
        var list = new List<Dictionary<string,object?>>();
        while (await r.ReadAsync())
        {
            string enc = r["plantilla_b64"]?.ToString() ?? "";
            string dec = string.IsNullOrEmpty(enc) ? "" : LocalCrypto.Decrypt(enc);
            list.Add(new Dictionary<string,object?>{ ["id"]=r["id"], ["documento"]=r["documento"], ["mano"]=r["mano"], ["dedo"]=r["dedo"], ["proceso_id"]=r["proceso_id"], ["etapa"]=r["etapa"], ["plantilla_b64"]=dec, ["firma"]=r["firma"], ["imagen_path"]=r["imagen_path"] });
        }
        return list;
    }
    public async Task DeleteLocalHuellaAsync(int id)
    {
        // Soft delete: el trigger trg_huellas_softdel la marca pending/delete para sync
        using var c = _conn.CreateCommand();
        c.CommandText = "UPDATE huellas SET deleted_at=$f WHERE id=$id AND tenant_key=$tk AND deleted_at IS NULL";
        c.Parameters.AddWithValue("$f", DateTime.UtcNow.ToString("o")); c.Parameters.AddWithValue("$id", id); c.Parameters.AddWithValue("$tk", TENANT_KEY);
        await c.ExecuteNonQueryAsync();
    }

    public async Task BackfillHuellaImagenAsync(string doc, int procId, string etapa, string mano, string dedo, string imgPath)
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "UPDATE huellas SET imagen_path=$ip WHERE tenant_key=$tk AND documento=$d AND proceso_id=$p AND etapa=$e AND mano=$m AND dedo=$de AND deleted_at IS NULL AND (imagen_path IS NULL OR imagen_path='')";
        c.Parameters.AddWithValue("$ip", imgPath); c.Parameters.AddWithValue("$tk", TENANT_KEY); c.Parameters.AddWithValue("$d", doc); c.Parameters.AddWithValue("$p", procId); c.Parameters.AddWithValue("$e", etapa); c.Parameters.AddWithValue("$m", mano); c.Parameters.AddWithValue("$de", dedo);
        await c.ExecuteNonQueryAsync();
    }

    public async Task<bool> HasHuellaImagenAsync(string doc, int procId, string etapa, string mano, string dedo)
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "SELECT imagen_path FROM huellas WHERE tenant_key=$tk AND documento=$d AND proceso_id=$p AND etapa=$e AND mano=$m AND dedo=$de AND deleted_at IS NULL LIMIT 1";
        c.Parameters.AddWithValue("$tk", TENANT_KEY); c.Parameters.AddWithValue("$d", doc); c.Parameters.AddWithValue("$p", procId); c.Parameters.AddWithValue("$e", etapa); c.Parameters.AddWithValue("$m", mano); c.Parameters.AddWithValue("$de", dedo);
        var v = await c.ExecuteScalarAsync();
        string s = v?.ToString() ?? "";
        return !string.IsNullOrWhiteSpace(s) && System.IO.File.Exists(s);
    }

    public async Task<string> GetNombreProcesoLocalAsync(int procId)
    {
        if (procId == 0) return "—";
        try
        {
            using var c = _conn.CreateCommand();
            c.CommandText = "SELECT nombre FROM procesos WHERE id=$id AND tenant_key=$tk";
            c.Parameters.AddWithValue("$id", procId); c.Parameters.AddWithValue("$tk", TENANT_KEY);
            var v = await c.ExecuteScalarAsync();
            string s = v?.ToString() ?? "";
            return string.IsNullOrWhiteSpace(s) ? $"Proceso {procId}" : s;
        } catch { return $"Proceso {procId}"; }
    }

    public async Task<bool> HasHuellaAsync(string doc, int procId, string etapa, string mano, string dedo)
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "SELECT COUNT(*) FROM huellas WHERE tenant_key=$tk AND documento=$d AND proceso_id=$p AND etapa=$e AND mano=$m AND dedo=$de AND deleted_at IS NULL";
        c.Parameters.AddWithValue("$tk", TENANT_KEY); c.Parameters.AddWithValue("$d", doc); c.Parameters.AddWithValue("$p", procId); c.Parameters.AddWithValue("$e", etapa); c.Parameters.AddWithValue("$m", mano); c.Parameters.AddWithValue("$de", dedo);
        var cnt = (long)(await c.ExecuteScalarAsync() ?? 0L);
        return cnt > 0;
    }

    public async Task<(int postulantes, int huellas, int pendientes)> GetLocalStatsAsync(int? processId = null)
    {
        async Task<int> Count(string sql)
        {
            using var c = _conn.CreateCommand();
            c.CommandText = sql;
            if (processId.HasValue)
            {
                c.CommandText += " AND proceso_id=$processId";
                c.Parameters.AddWithValue("$processId", processId.Value);
            }
            c.Parameters.AddWithValue("$tk", TENANT_KEY);
            return Convert.ToInt32(await c.ExecuteScalarAsync() ?? 0);
        }
        int p = (await GetPostulantesAsync(processId ?? 0)).Count;
        int h = await Count("SELECT COUNT(*) FROM huellas WHERE tenant_key=$tk AND deleted_at IS NULL");
        int pend = await Count("SELECT COUNT(*) FROM huellas WHERE tenant_key=$tk AND deleted_at IS NULL AND (estado='pendiente_sync' OR sync_state='pending')");
        return (p, h, pend);
    }

    public async Task<List<(string key, int count)>> QueryCountsAsync(string sql)
    {
        using var c = _conn.CreateCommand();
        c.CommandText = sql;
        c.Parameters.AddWithValue("$tk", TENANT_KEY);
        using var r = await c.ExecuteReaderAsync();
        var list = new List<(string, int)>();
        while (await r.ReadAsync())
            list.Add((r.IsDBNull(0) ? "—" : r.GetValue(0)?.ToString() ?? "—", Convert.ToInt32(r.GetValue(1))));
        return list;
    }

    public async Task LogAsync(string accion, string doc, string detalle)
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "INSERT INTO auditoria_local(tenant_key,accion,documento,detalle,fecha) VALUES($tk,$a,$d,$de,$f)";
        c.Parameters.AddWithValue("$tk", TENANT_KEY); c.Parameters.AddWithValue("$a", accion); c.Parameters.AddWithValue("$d", doc); c.Parameters.AddWithValue("$de", detalle); c.Parameters.AddWithValue("$f", DateTime.UtcNow.ToString("o"));
        await c.ExecuteNonQueryAsync();
    }

    public async Task AddOutboxAsync(string uuid, string doc, int procId, string etapa, string mano, string dedo, string? imgPath)
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "INSERT OR IGNORE INTO outbox(client_uuid, tenant_key, documento, proceso_id, etapa, mano, dedo, imagen_b64, plantilla_b64, firma, created_at, estado) VALUES($u,$tk,$d,$p,$e,$m,$de,$im,$pl,$f,$c,'pending')";
        c.Parameters.AddWithValue("$u", uuid); c.Parameters.AddWithValue("$tk", TENANT_KEY); c.Parameters.AddWithValue("$d", doc); c.Parameters.AddWithValue("$p", procId); c.Parameters.AddWithValue("$e", etapa); c.Parameters.AddWithValue("$m", mano); c.Parameters.AddWithValue("$de", dedo); c.Parameters.AddWithValue("$im", (object?)imgPath ?? DBNull.Value); c.Parameters.AddWithValue("$pl", DBNull.Value); c.Parameters.AddWithValue("$f", DBNull.Value); c.Parameters.AddWithValue("$c", DateTime.UtcNow.ToString("o"));
        await c.ExecuteNonQueryAsync();
    }

    public async Task<List<Dictionary<string,object?>>> GetPendingOutboxAsync(int limit = 100)
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "SELECT client_uuid, documento, proceso_id, etapa, mano, dedo, imagen_b64 FROM outbox WHERE tenant_key=$tk AND estado='pending' ORDER BY id LIMIT $l";
        c.Parameters.AddWithValue("$tk", TENANT_KEY); c.Parameters.AddWithValue("$l", limit);
        using var r = await c.ExecuteReaderAsync();
        var list = new List<Dictionary<string,object?>>();
        while (await r.ReadAsync())
            list.Add(new Dictionary<string,object?>{ ["client_uuid"]=r["client_uuid"], ["documento"]=r["documento"], ["proceso_id"]=r["proceso_id"], ["etapa"]=r["etapa"], ["mano"]=r["mano"], ["dedo"]=r["dedo"], ["imagen_path"]=r["imagen_b64"] });
        return list;
    }

    public async Task MarkOutboxAsync(string uuid, string estado, string? error = null)
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "UPDATE outbox SET estado=$e, attempts=attempts+1, last_error=$err WHERE client_uuid=$u AND tenant_key=$tk";
        c.Parameters.AddWithValue("$e", estado); c.Parameters.AddWithValue("$err", (object?)error ?? DBNull.Value); c.Parameters.AddWithValue("$u", uuid); c.Parameters.AddWithValue("$tk", TENANT_KEY);
        await c.ExecuteNonQueryAsync();
    }

    public async Task<int> RepairOutboxAsync()
    {
        int n = 0;
        using var c = _conn.CreateCommand();
        c.CommandText = "SELECT id, documento, proceso_id, etapa, mano, dedo, imagen_path FROM huellas WHERE tenant_key=$tk AND estado='pendiente_sync' AND deleted_at IS NULL AND (client_uuid IS NULL OR client_uuid='')";
        c.Parameters.AddWithValue("$tk", TENANT_KEY);
        using var r = await c.ExecuteReaderAsync();
        var rows = new List<Dictionary<string,object?>>();
        while (await r.ReadAsync())
            rows.Add(new Dictionary<string,object?>{ ["id"]=r["id"], ["documento"]=r["documento"], ["proceso_id"]=r["proceso_id"], ["etapa"]=r["etapa"], ["mano"]=r["mano"], ["dedo"]=r["dedo"], ["imagen_path"]=r["imagen_path"] });
        r.Close();
        foreach (var h in rows)
        {
            string uuid = Guid.NewGuid().ToString();
            using var ins = _conn.CreateCommand();
            ins.CommandText = "INSERT OR IGNORE INTO outbox(client_uuid, tenant_key, documento, proceso_id, etapa, mano, dedo, imagen_b64, created_at, estado) VALUES($u,$tk,$d,$p,$e,$m,$de,$im,$c,'pending')";
            ins.Parameters.AddWithValue("$u", uuid); ins.Parameters.AddWithValue("$tk", TENANT_KEY); ins.Parameters.AddWithValue("$d", h["documento"]); ins.Parameters.AddWithValue("$p", h["proceso_id"]); ins.Parameters.AddWithValue("$e", h["etapa"]); ins.Parameters.AddWithValue("$m", h["mano"]); ins.Parameters.AddWithValue("$de", h["dedo"]); ins.Parameters.AddWithValue("$im", h["imagen_path"]); ins.Parameters.AddWithValue("$c", DateTime.UtcNow.ToString("o"));
            await ins.ExecuteNonQueryAsync();
            using var upd = _conn.CreateCommand();
            upd.CommandText = "UPDATE huellas SET client_uuid=$u, sync_state='pending' WHERE id=$id";
            upd.Parameters.AddWithValue("$u", uuid); upd.Parameters.AddWithValue("$id", h["id"]);
            await upd.ExecuteNonQueryAsync();
            n++;
        }
        return n;
    }

    public async Task<List<Dictionary<string,object?>>> GetConflictsAsync()
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "SELECT client_uuid, documento, proceso_id, etapa, mano, dedo, imagen_b64, last_error FROM outbox WHERE tenant_key=$tk AND estado='conflict' ORDER BY id DESC LIMIT 200";
        c.Parameters.AddWithValue("$tk", TENANT_KEY);
        using var r = await c.ExecuteReaderAsync();
        var list = new List<Dictionary<string,object?>>();
        while (await r.ReadAsync())
            list.Add(new Dictionary<string,object?>{ ["client_uuid"]=r["client_uuid"], ["documento"]=r["documento"], ["proceso_id"]=r["proceso_id"], ["etapa"]=r["etapa"], ["mano"]=r["mano"], ["dedo"]=r["dedo"], ["imagen_path"]=r["imagen_b64"], ["error"]=r["last_error"] });
        return list;
    }

    public async Task DeleteOutboxAsync(string uuid)
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "DELETE FROM outbox WHERE client_uuid=$u AND tenant_key=$tk";
        c.Parameters.AddWithValue("$u", uuid); c.Parameters.AddWithValue("$tk", TENANT_KEY);
        await c.ExecuteNonQueryAsync();
    }

    public async Task<string?> GetSyncCursorAsync()
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "SELECT cursor FROM sync_state WHERE id=1";
        var v = await c.ExecuteScalarAsync();
        string s = v?.ToString() ?? "";
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    public async Task SetSyncCursorAsync(string cursor)
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "INSERT INTO sync_state(id, cursor) VALUES(1,$c) ON CONFLICT(id) DO UPDATE SET cursor=$c";
        c.Parameters.AddWithValue("$c", cursor);
        await c.ExecuteNonQueryAsync();
    }

    public async Task<int> CountPendingOutboxAsync()
    {
        using var c = _conn.CreateCommand();
        c.CommandText = "SELECT COUNT(*) FROM outbox WHERE tenant_key=$tk AND estado='pending'";
        c.Parameters.AddWithValue("$tk", TENANT_KEY);
        return Convert.ToInt32(await c.ExecuteScalarAsync() ?? 0);
    }

    public void Dispose() => _conn.Dispose();
}
