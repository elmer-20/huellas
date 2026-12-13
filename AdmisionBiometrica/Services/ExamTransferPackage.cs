using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Microsoft.Data.Sqlite;
using SourceAFIS;

namespace AdmisionBiometrica.Services;

internal sealed class ExamTransferPackage : IDisposable
{
    private const int MaxEntry = 24 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly ZipArchive? _archive;
    private readonly SqliteConnection? _sqlite;
    private readonly byte[] _key;
    private readonly byte[] _resultKey;
    private readonly string _attendancePath;
    private readonly string _distributionPath;
    private readonly string _mediaPath;
    private string? _sqlitePath;
    private readonly Dictionary<string, Candidate> _candidates;
    private string _loggedInUser = "";
    private readonly List<(Candidate Candidate, Print Print, FingerprintTemplate Template)> _prints = new();
    private bool _printsLoaded;

    internal sealed record Manifest(int Version, Guid PaqueteId, int ProcesoId, string Proceso, string Usuario,
        string Operador, double Umbral, string ClaveResultados, int Inscritos = 0, string Rol = "operador",
        string Codigo = "");
    private sealed record OperatorAccess(Guid PaqueteId, string Usuario, string Operador, string ClaveResultados,
        string ClavePadron, string Rol = "operador");
    internal sealed record Candidate(string Dni, string Nombres, string Proceso, string Programa,
        string Pabellon, string Aula, string? FotoB64, bool Incidente, Print[] Huellas,
        string Asiento = "", string Modalidad = "");
    internal sealed record CandidateSummary(string Dni, string Nombres, string Programa, string Pabellon,
        string Aula, string Asiento, string Modalidad, bool TieneFoto, int CantidadHuellas);
    internal sealed record LocalOperator(string Usuario, string Nombre, string Rol, bool Activo);
    internal sealed record Print(int Id, int? ProcesoId, string Mano, string Dedo, string PlantillaB64,
        string? ImagenPath = null);
    internal sealed record Attendance(Guid Id, string Dni, DateTimeOffset Fecha, string Canal,
        string Mano, string Dedo, string? CapturaB64, string Usuario = "",
        string Condicion = "verificada", string Motivo = "");
    internal sealed record Incident(Guid Id, string Dni, DateTimeOffset Fecha, string Estado,
        string Motivo, string Usuario, string CapturaB64, string? ResultadoJson = null,
        string? Resolucion = null, string? ResolucionMotivo = null, string Mano = "", string Dedo = "");
    private sealed record Assignment(string Nombres, string Programa, string Pabellon, string Aula,
        string Asiento = "", string Modalidad = "");

    internal Manifest Info { get; private set; }
    internal int Count => _sqlite is null ? _candidates.Count : Info.Inscritos;
    internal int AttendanceCount => Directory.Exists(_attendancePath) ? Directory.EnumerateFiles(_attendancePath, "*.dat").Count() : 0;
    internal int DoorAttendanceCount => GetAttendances().Count(row => row.Canal == "puerta");
    internal int BiometricAttendanceCount => GetAttendances().Count(row => row.Canal == "biometrica")
        + ReadDuplicateCounts().Where(item => item.Key.EndsWith(":biometrica", StringComparison.Ordinal)).Sum(item => item.Value);
    internal int DuplicateAttendanceCount => ReadDuplicateCounts().Values.Sum();
    internal string Operator => Info.Operador;
    internal string LanGroupId => Convert.ToHexString(SHA256.HashData(_key))[..24];
    internal byte[] LanGroupKey => SHA256.HashData(_key);
    internal static string LocalStorage => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AdmisionBiometrica", "ExamenUSB");

    internal ExamTransferPackage(string path, string usuario, string password, string storage)
    {
        var directory = Path.Combine(storage, "padrones");
        bool sqlite = string.Equals(Path.GetExtension(path), ".sqlite", StringComparison.OrdinalIgnoreCase);
        Directory.CreateDirectory(directory);
        if (!sqlite && string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var bundle = ZipFile.OpenRead(path);
            var rosterEntry = bundle.GetEntry("padron-examen.sqlite");
            if (rosterEntry is not null)
            {
                string extracted = Path.Combine(directory, Path.GetFileNameWithoutExtension(path) + "-" + Guid.NewGuid().ToString("N") + ".sqlite");
                rosterEntry.ExtractToFile(extracted);
                path = extracted;
                sqlite = true;
            }
        }
        string? temp = null;
        if (sqlite && !string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), directory, StringComparison.OrdinalIgnoreCase))
        {
            using var source = File.OpenRead(path);
            string digest = Convert.ToHexString(SHA256.HashData(source));
            string writableCopy = Path.Combine(directory, Path.GetFileNameWithoutExtension(path) + "-" + digest[..16] + ".sqlite");
            if (!File.Exists(writableCopy))
            {
                try { File.Copy(path, writableCopy); }
                catch (IOException) when (File.Exists(writableCopy)) { }
            }
            path = writableCopy;
        }
        else if (!sqlite && !string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), directory, StringComparison.OrdinalIgnoreCase))
        {
            temp = Path.Combine(directory, Guid.NewGuid() + ".tmp");
            try { File.Copy(path, temp); }
            catch { File.Delete(temp); throw; }
            path = temp;
        }
        try
        {
            if (sqlite)
            {
                _sqlitePath = Path.GetFullPath(path);
                _sqlite = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false
                }.ToString());
                _sqlite.Open();
                using var safeSchema = _sqlite.CreateCommand();
                safeSchema.CommandText = "PRAGMA trusted_schema=OFF";
                safeSchema.ExecuteNonQuery();
            }
            else
            {
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                try { _archive = new ZipArchive(stream, ZipArchiveMode.Read); }
                catch { stream.Dispose(); throw; }
            }
            string user = usuario.Trim().ToLowerInvariant();
            _loggedInUser = user;
            OperatorAccess? access = null;
            string prefix = $"operadores/{user}";
            bool shared = sqlite || _archive!.GetEntry("salt") is null;
            if (shared && (!System.Text.RegularExpressions.Regex.IsMatch(user, @"\A[a-z0-9][a-z0-9_.-]{1,63}\z") ||
                           (!sqlite && _archive!.GetEntry($"{prefix}.salt") is null)))
                throw new CryptographicException("Usuario o clave local incorrectos.");
            var salt = sqlite ? ReadSqlite("SELECT sal FROM operadores WHERE usuario = $id", user, 16)
                ?? throw new CryptographicException("Usuario o clave local incorrectos.")
                : Read(_archive!, shared ? $"{prefix}.salt" : "salt", 16);
            if (salt.Length != 16) throw new InvalidDataException("Formato de padrón inválido.");
            _key = Rfc2898DeriveBytes.Pbkdf2(password, salt, 310_000, HashAlgorithmName.SHA256, 32);
            if (shared)
            {
                access = sqlite
                    ? Decode<OperatorAccess>(prefix, ReadSqlite("SELECT acceso FROM operadores WHERE usuario = $id", user, MaxEntry))
                    : ReadRoster<OperatorAccess>($"{prefix}.json");
                CryptographicOperations.ZeroMemory(_key);
                _key = Convert.FromHexString(access.ClavePadron);
                if (_key.Length != 32) throw new InvalidDataException("La clave del padrón no es válida.");
            }
            Info = sqlite ? Decode<Manifest>("proceso", ReadSqlite("SELECT datos FROM metadatos WHERE nombre = $id", "proceso", MaxEntry))
                : ReadRoster<Manifest>("manifest.json");
            if (access is not null)
                Info = Info with { PaqueteId = access.PaqueteId, Usuario = access.Usuario,
                    Operador = access.Operador, ClaveResultados = access.ClaveResultados, Rol = access.Rol };
            if ((sqlite ? Info.Version is not (3 or 4 or 5 or 6 or 7) : Info.Version != (shared ? 2 : 1)) ||
                !string.Equals(Info.Usuario, user, StringComparison.Ordinal))
                throw new InvalidDataException("El paquete no corresponde a este usuario.");
            _resultKey = Convert.FromBase64String(Info.ClaveResultados);
            if (_resultKey.Length != 32 || Info.ProcesoId <= 0 || Info.PaqueteId == Guid.Empty ||
                !double.IsFinite(Info.Umbral) || Info.Umbral <= 0 ||
                Info.Rol is not ("operador" or "administrador"))
                throw new InvalidDataException("El paquete contiene una configuración inválida.");
            if (sqlite && Info.Version is 4 or 5 or 6 or 7 && access is not null)
            {
                EnsureLocalOperatorMetadata(user, access);
                using var enabled = _sqlite!.CreateCommand();
                enabled.CommandText = "SELECT activo FROM operadores_admin WHERE usuario=$usuario";
                enabled.Parameters.AddWithValue("$usuario", user);
                if (Convert.ToInt64(enabled.ExecuteScalar()) == 0)
                    throw new CryptographicException("Esta cuenta local está desactivada en el padrón.");
            }
            _attendancePath = Path.Combine(storage, "asistencias", Info.PaqueteId.ToString());
            _distributionPath = Path.Combine(storage, "distribuciones", Info.PaqueteId.ToString());
            _mediaPath = Path.Combine(storage, "archivos", Info.PaqueteId.ToString());
            _candidates = new(StringComparer.Ordinal);
            if (sqlite)
            {
                using var count = _sqlite!.CreateCommand();
                count.CommandText = "SELECT COUNT(*) FROM postulantes";
                if (Info.Inscritos <= 0 || !Equals(count.ExecuteScalar(), (long)Info.Inscritos))
                    throw new InvalidDataException("El padrón está incompleto.");
                ExportRosterImages();
                return;
            }
            var names = _archive!.Entries.Where(e => e.FullName.StartsWith("candidatos/", StringComparison.Ordinal))
                .Select(entry => entry.FullName).Order(StringComparer.Ordinal);
            var expected = ReadRoster<string[]>("candidatos.json");
            if (expected.Length == 0 || !names.SequenceEqual(expected.Order(StringComparer.Ordinal)))
                throw new InvalidDataException("El padrón está incompleto.");
            foreach (string entry in expected)
            {
                var row = ReadRoster<Candidate>(entry);
                if (!IsDni(row.Dni) || entry != $"candidatos/{row.Dni}.json")
                    throw new InvalidDataException("DNI de postulante inválido en el paquete.");
                var candidate = row with { FotoB64 = null, Huellas = Array.Empty<Print>() };
                _candidates.Add(row.Dni, candidate);
                foreach (var print in row.Huellas)
                    _prints.Add((candidate, print, LocalMatcherService.FromBase64(print.PlantillaB64)));
            }
            if (temp is not null) File.Move(temp, Path.Combine(directory, $"{Info.PaqueteId}.zip"), overwrite: true);
        }
        catch
        {
            Dispose();
            throw;
        }
        finally { if (temp is not null) File.Delete(temp); }
    }

    internal static bool IsDni(string value) => value.Length == 8 && value.All(c => c is >= '0' and <= '9');

    internal Candidate Find(string dni)
    {
        if (_sqlite is not null)
        {
            var person = Info.Version == 3
                ? ReadSqlite("SELECT datos FROM postulantes WHERE dni = $id", dni, MaxEntry) is { } legacy
                    ? DecodeCandidate(dni, legacy) : null
                : ReadSqliteCandidate(dni);
            if (person is not null)
            {
                person = ApplyAssignment(person);
                var prints = ReadSqlite("SELECT datos FROM huellas WHERE dni = $id", dni, MaxEntry);
                return person with { Huellas = prints is null ? Array.Empty<Print>() : DecodePrints(dni, prints) };
            }
        }
        else if (_candidates.ContainsKey(dni)) return ApplyAssignment(ReadRoster<Candidate>($"candidatos/{dni}.json"));
        throw new InvalidOperationException("El DNI no está inscrito en este proceso.");
    }

    internal IReadOnlyList<Candidate> GetCandidates()
    {
        if (_sqlite is null) return _candidates.Keys.Select(Find).ToArray();
        using var command = _sqlite.CreateCommand();
        command.CommandText = "SELECT dni FROM postulantes ORDER BY dni";
        using var rows = command.ExecuteReader();
        var dnis = new List<string>();
        while (rows.Read()) dnis.Add(rows.GetString(0));
        rows.Close();
        return dnis.Select(Find).ToArray();
    }

    internal IReadOnlyList<CandidateSummary> GetCandidateSummaries() => GetCandidates().Select(person =>
        new CandidateSummary(person.Dni, person.Nombres, person.Programa, person.Pabellon, person.Aula, person.Asiento, person.Modalidad,
            !string.IsNullOrWhiteSpace(person.FotoB64), person.Huellas.Length)).ToArray();

    internal void SaveCandidate(string dni, string name, string program, string building, string room, string seat, bool create)
    {
        if (_sqlite is null || Info.Version is not (4 or 5 or 6 or 7)) throw new InvalidOperationException("La edición local requiere un padrón SQLite versión 4 o posterior.");
        if (!IsDni(dni)) throw new InvalidOperationException("El DNI debe tener ocho dígitos.");
        if (name.Trim().Length is 0 or > 240 || program.Trim().Length > 240 || building.Trim().Length > 120 || room.Trim().Length > 120)
            throw new InvalidOperationException("Revise los nombres, programa, pabellón y aula.");
        seat = seat.Trim();
        if (seat.Length > 0 && (seat.Length > 20 || !seat.All(char.IsDigit)))
            throw new InvalidOperationException("El asiento debe tener hasta 20 dígitos.");
        if (seat.Length == 1) seat = seat.PadLeft(2, '0');
        if (!create) _ = Find(dni);
        using var transaction = _sqlite.BeginTransaction();
        using var command = _sqlite.CreateCommand(); command.Transaction = transaction;
        if (create)
        {
            command.CommandText = Info.Version >= 7
                ? "INSERT INTO postulantes(dni,nombres,proceso,programa,pabellon,aula,asiento,incidente,foto) VALUES($dni,$nombres,$proceso,$programa,$pabellon,$aula,$asiento,0,$foto)"
                : "INSERT INTO postulantes(dni,nombres,proceso,programa,pabellon,aula,incidente,foto) VALUES($dni,$nombres,$proceso,$programa,$pabellon,$aula,0,$foto)";
            command.Parameters.AddWithValue("$dni", dni);
            command.Parameters.AddWithValue("$proceso", Info.Proceso);
            command.Parameters.AddWithValue("$foto", Info.Version >= 5
                ? Array.Empty<byte>() : Encrypt($"fotos/{dni}", _key, Array.Empty<byte>()));
        }
        else
        {
            command.CommandText = Info.Version >= 7
                ? "UPDATE postulantes SET nombres=$nombres,programa=$programa,pabellon=$pabellon,aula=$aula,asiento=$asiento WHERE dni=$dni"
                : "UPDATE postulantes SET nombres=$nombres,programa=$programa,pabellon=$pabellon,aula=$aula WHERE dni=$dni";
            command.Parameters.AddWithValue("$dni", dni);
        }
        command.Parameters.AddWithValue("$nombres", name.Trim());
        command.Parameters.AddWithValue("$programa", program.Trim());
        command.Parameters.AddWithValue("$pabellon", building.Trim());
        command.Parameters.AddWithValue("$aula", room.Trim());
        if (Info.Version >= 7) command.Parameters.AddWithValue("$asiento", seat);
        command.ExecuteNonQuery();
        if (create)
        {
            using var count = _sqlite.CreateCommand(); count.Transaction = transaction;
            count.CommandText = "SELECT COUNT(*) FROM postulantes";
            Info = Info with { Inscritos = Convert.ToInt32(count.ExecuteScalar()) };
            using var metadata = _sqlite.CreateCommand(); metadata.Transaction = transaction;
            metadata.CommandText = "UPDATE metadatos SET datos=$datos WHERE nombre='proceso'";
            metadata.Parameters.AddWithValue("$datos", Encrypt("proceso", _key, JsonSerializer.SerializeToUtf8Bytes(Info, Json)));
            metadata.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private void EnsureLocalOperatorMetadata(string user, OperatorAccess access)
    {
        using var create = _sqlite!.CreateCommand();
        create.CommandText = "CREATE TABLE IF NOT EXISTS operadores_admin (usuario TEXT PRIMARY KEY, nombre TEXT NOT NULL, rol TEXT NOT NULL, activo INTEGER NOT NULL, acceso BLOB NOT NULL) WITHOUT ROWID";
        create.ExecuteNonQuery();
        using var insert = _sqlite.CreateCommand();
        insert.CommandText = "INSERT OR IGNORE INTO operadores_admin(usuario,nombre,rol,activo,acceso) VALUES($usuario,$nombre,$rol,1,$acceso)";
        insert.Parameters.AddWithValue("$usuario", user);
        insert.Parameters.AddWithValue("$nombre", access.Operador);
        insert.Parameters.AddWithValue("$rol", access.Rol);
        insert.Parameters.AddWithValue("$acceso", Encrypt($"operadores-admin/{user}", _key, JsonSerializer.SerializeToUtf8Bytes(access, Json)));
        insert.ExecuteNonQuery();
    }

    internal IReadOnlyList<LocalOperator> GetLocalOperators()
    {
        using var command = _sqlite!.CreateCommand();
        command.CommandText = "SELECT o.usuario, COALESCE(a.nombre,''), COALESCE(a.rol,'operador'), COALESCE(a.activo,1) " +
            "FROM operadores o LEFT JOIN operadores_admin a ON a.usuario=o.usuario ORDER BY o.usuario";
        using var rows = command.ExecuteReader();
        var result = new List<LocalOperator>();
        while (rows.Read()) result.Add(new LocalOperator(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetInt64(3) != 0));
        return result;
    }

    internal void SaveLocalOperator(string user, string name, string oldPassword, string password, string role, bool active)
    {
        if (_sqlite is null || Info.Version is not (4 or 5 or 6 or 7)) throw new InvalidOperationException("La gestión local de cuentas requiere un padrón SQLite versión 4 o posterior.");
        user = user.Trim().ToLowerInvariant(); name = name.Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(user, @"\A[a-z0-9][a-z0-9_.-]{1,63}\z") || name.Length is 0 or > 160)
            throw new InvalidOperationException("Ingrese un usuario local válido y un nombre de hasta 160 caracteres.");
        if (password.Length is < 5 or > 128) throw new InvalidOperationException("La clave local debe tener entre 5 y 128 caracteres.");
        if (role is not ("administrador" or "operador")) throw new InvalidOperationException("Seleccione un rol local válido.");
        if (user == _loggedInUser && (!active || role != "administrador"))
            throw new InvalidOperationException("No puede desactivar ni quitar el rol de administrador a la cuenta con la que inició sesión.");

        OperatorAccess access;
        using (var existing = _sqlite.CreateCommand())
        {
            existing.CommandText = "SELECT acceso FROM operadores_admin WHERE usuario=$usuario";
            existing.Parameters.AddWithValue("$usuario", user);
            var value = existing.ExecuteScalar();
            if (value is byte[] envelope)
            {
                access = JsonSerializer.Deserialize<OperatorAccess>(Decrypt($"operadores-admin/{user}", _key, envelope), Json)
                    ?? throw new InvalidDataException("Los datos de la cuenta local están dañados.");
                access = access with { Operador = name, Rol = role };
            }
            else
            {
                using var found = _sqlite.CreateCommand(); found.CommandText = "SELECT 1 FROM operadores WHERE usuario=$usuario";
                found.Parameters.AddWithValue("$usuario", user);
                if (found.ExecuteScalar() is not null)
                {
                    if (oldPassword.Length == 0) throw new InvalidOperationException("Este padrón antiguo requiere la clave actual del operador para poder editar su cuenta.");
                    using var old = _sqlite.CreateCommand(); old.CommandText = "SELECT sal,acceso FROM operadores WHERE usuario=$usuario";
                    old.Parameters.AddWithValue("$usuario", user);
                    using var rows = old.ExecuteReader(); rows.Read();
                    byte[] oldSalt = rows.GetFieldValue<byte[]>(0), oldEnvelope = rows.GetFieldValue<byte[]>(1);
                    byte[] oldKey = Rfc2898DeriveBytes.Pbkdf2(oldPassword, oldSalt, 310_000, HashAlgorithmName.SHA256, 32);
                    try
                    {
                        access = JsonSerializer.Deserialize<OperatorAccess>(Decrypt($"operadores/{user}", oldKey, oldEnvelope), Json)
                            ?? throw new InvalidDataException("Los datos protegidos de la cuenta están dañados.");
                        access = access with { Operador = name, Rol = role };
                    }
                    catch (CryptographicException) { throw new InvalidOperationException("La clave actual del operador no es correcta."); }
                    finally { CryptographicOperations.ZeroMemory(oldKey); }
                }
                else
                {
                    byte[] resultKey = RandomNumberGenerator.GetBytes(32);
                    access = new OperatorAccess(Guid.NewGuid(), user, name, Convert.ToBase64String(resultKey), Convert.ToHexString(_key), role);
                    CryptographicOperations.ZeroMemory(resultKey);
                }
            }
        }

        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] userKey = Rfc2898DeriveBytes.Pbkdf2(password, salt, 310_000, HashAlgorithmName.SHA256, 32);
        try
        {
            byte[] userEnvelope = Encrypt($"operadores/{user}", userKey, JsonSerializer.SerializeToUtf8Bytes(access, Json));
            byte[] adminEnvelope = Encrypt($"operadores-admin/{user}", _key, JsonSerializer.SerializeToUtf8Bytes(access, Json));
            using var transaction = _sqlite.BeginTransaction();
            using var account = _sqlite.CreateCommand(); account.Transaction = transaction;
            account.CommandText = "INSERT INTO operadores(usuario,sal,acceso) VALUES($usuario,$sal,$acceso) " +
                "ON CONFLICT(usuario) DO UPDATE SET sal=excluded.sal,acceso=excluded.acceso";
            account.Parameters.AddWithValue("$usuario", user); account.Parameters.AddWithValue("$sal", salt);
            account.Parameters.AddWithValue("$acceso", userEnvelope); account.ExecuteNonQuery();
            using var metadata = _sqlite.CreateCommand(); metadata.Transaction = transaction;
            metadata.CommandText = "INSERT INTO operadores_admin(usuario,nombre,rol,activo,acceso) VALUES($usuario,$nombre,$rol,$activo,$acceso) " +
                "ON CONFLICT(usuario) DO UPDATE SET nombre=excluded.nombre,rol=excluded.rol,activo=excluded.activo,acceso=excluded.acceso";
            metadata.Parameters.AddWithValue("$usuario", user); metadata.Parameters.AddWithValue("$nombre", name);
            metadata.Parameters.AddWithValue("$rol", role); metadata.Parameters.AddWithValue("$activo", active ? 1 : 0);
            metadata.Parameters.AddWithValue("$acceso", adminEnvelope); metadata.ExecuteNonQuery();
            transaction.Commit();
        }
        finally { CryptographicOperations.ZeroMemory(userKey); CryptographicOperations.ZeroMemory(salt); }
    }

    internal void UpdateAssignment(string dni, string program, string building, string room, string seat)
    {
        var candidate = Find(dni);
        if (_sqlite is not null && Info.Version is 4 or 5 or 6 or 7)
        {
            using var transaction = _sqlite.BeginTransaction();
            using var update = _sqlite.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = Info.Version >= 7
                ? "UPDATE postulantes SET programa = $programa, pabellon = $pabellon, aula = $aula, asiento = $asiento WHERE dni = $dni"
                : "UPDATE postulantes SET programa = $programa, pabellon = $pabellon, aula = $aula WHERE dni = $dni";
            update.Parameters.AddWithValue("$programa", program);
            update.Parameters.AddWithValue("$pabellon", building);
            update.Parameters.AddWithValue("$aula", room);
            if (Info.Version >= 7) update.Parameters.AddWithValue("$asiento", seat);
            update.Parameters.AddWithValue("$dni", dni);
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("El DNI no existe en el padrón local.");
            using var journal = _sqlite.CreateCommand();
            journal.Transaction = transaction;
            journal.CommandText = Info.Version >= 7
                ? "INSERT INTO distribucion_local (dni,nombres,programa,pabellon,aula,asiento) VALUES ($dni,$nombres,$programa,$pabellon,$aula,$asiento) " +
                  "ON CONFLICT(dni) DO UPDATE SET nombres=excluded.nombres, programa=excluded.programa, pabellon=excluded.pabellon, aula=excluded.aula, asiento=excluded.asiento"
                : "INSERT INTO distribucion_local VALUES ($dni, $nombres, $programa, $pabellon, $aula) " +
                  "ON CONFLICT(dni) DO UPDATE SET nombres=excluded.nombres, programa=excluded.programa, pabellon=excluded.pabellon, aula=excluded.aula";
            journal.Parameters.AddWithValue("$dni", dni);
            journal.Parameters.AddWithValue("$nombres", candidate.Nombres);
            journal.Parameters.AddWithValue("$programa", program);
            journal.Parameters.AddWithValue("$pabellon", building);
            journal.Parameters.AddWithValue("$aula", room);
            if (Info.Version >= 7) journal.Parameters.AddWithValue("$asiento", seat);
            journal.ExecuteNonQuery();
            transaction.Commit();
            return;
        }
        Directory.CreateDirectory(_distributionPath);
        string name = $"distribucion/{dni}";
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(new Assignment(candidate.Nombres, program, building, room,
            seat, candidate.Modalidad), Json);
        File.WriteAllBytes(Path.Combine(_distributionPath, dni + ".dat"), Encrypt(name, _key, data));
    }

    internal int ImportPhotos(string folder)
    {
        if (_sqlite is null || Info.Version is not (4 or 5 or 6 or 7)) throw new InvalidOperationException("La importación local requiere un padrón SQLite versión 4 o posterior.");
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly)
            .Where(path => new[] { ".jpg", ".jpeg", ".png", ".bmp" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)).ToArray();
        var photos = new List<(string Dni, byte[] Image)>();
        foreach (string file in files)
        {
            string dni = Path.GetFileNameWithoutExtension(file);
            if (!IsDni(dni)) continue;
            _ = Find(dni);
            byte[] image = File.ReadAllBytes(file);
            if (image.Length is 0 or > MaxEntry) throw new InvalidDataException($"Foto inválida o demasiado grande: {Path.GetFileName(file)}");
            photos.Add((dni, image));
        }
        int imported = 0;
        using var transaction = _sqlite.BeginTransaction();
        foreach (var photo in photos)
        {
            using var update = _sqlite.CreateCommand(); update.Transaction = transaction;
            update.CommandText = "UPDATE postulantes SET foto=$foto WHERE dni=$dni";
            update.Parameters.AddWithValue("$foto", Info.Version >= 5
                ? photo.Image : Encrypt($"fotos/{photo.Dni}", _key, photo.Image));
            update.Parameters.AddWithValue("$dni", photo.Dni);
            if (update.ExecuteNonQuery() == 1) imported++;
        }
        transaction.Commit();
        return imported;
    }

    internal int ImportFingerprints(string folder)
    {
        if (_sqlite is null || Info.Version is not (4 or 5 or 6 or 7)) throw new InvalidOperationException("La importación local requiere un padrón SQLite versión 4 o posterior.");
        var (right, left) = FingerprintImportFiles.Read(folder);
        var items = right.Select(pair => (pair.Key, Path: pair.Value, Hand: "derecha"))
            .Concat(left.Select(pair => (pair.Key, Path: pair.Value, Hand: "izquierda"))).ToArray();
        var prepared = new List<(string Dni, string Path, byte[] Image, List<Print> Prints)>();
        foreach (var item in items)
        {
            if (!IsDni(item.Key)) continue;
            _ = Find(item.Key);
            byte[] image = File.ReadAllBytes(item.Path);
            if (image.Length is 0 or > MaxEntry) throw new InvalidDataException($"Imagen de huella inválida: {Path.GetFileName(item.Path)}");
            string path = $"imagenes-huellas/{item.Key}/{item.Hand}-indice{ImageExtension(image)}";
            var existing = ReadSqlite("SELECT datos FROM huellas WHERE dni = $id", item.Key, MaxEntry);
            var prints = existing is null ? new List<Print>() : DecodePrints(item.Key, existing).ToList();
            if (prints.Any(print => print.ProcesoId == Info.ProcesoId && print.Mano == item.Hand && print.Dedo == "indice"))
                throw new InvalidDataException($"Ya existe una huella {item.Hand} para el DNI {item.Key}; no se reemplazó.");
            int id = prints.Count == 0 ? 1 : prints.Max(print => print.Id) + 1;
            string template = LocalMatcherService.ToBase64(LocalMatcherService.Extract(image));
            prints.Add(new Print(id, Info.ProcesoId, item.Hand, "indice", template, path));
            prepared.Add((item.Key, path, image, prints));
        }
        int imported = 0;
        using var transaction = _sqlite.BeginTransaction();
        foreach (var item in prepared)
        {
            using var imageCommand = _sqlite.CreateCommand(); imageCommand.Transaction = transaction;
            imageCommand.CommandText = "INSERT INTO imagenes_huellas(ruta,datos) VALUES($ruta,$datos)";
            imageCommand.Parameters.AddWithValue("$ruta", item.Path); imageCommand.Parameters.AddWithValue("$datos", Info.Version >= 6 ? item.Image : Encrypt(item.Path, _key, item.Image)); imageCommand.ExecuteNonQuery();
            using var printCommand = _sqlite.CreateCommand(); printCommand.Transaction = transaction;
            printCommand.CommandText = "INSERT INTO huellas(dni,datos) VALUES($dni,$datos) ON CONFLICT(dni) DO UPDATE SET datos=excluded.datos";
            printCommand.Parameters.AddWithValue("$dni", item.Dni); printCommand.Parameters.AddWithValue("$datos", Info.Version >= 6
                ? JsonSerializer.SerializeToUtf8Bytes(item.Prints, Json)
                : Encrypt($"huellas/{item.Dni}", _key, JsonSerializer.SerializeToUtf8Bytes(item.Prints, Json)));
            printCommand.ExecuteNonQuery(); imported++;
        }
        transaction.Commit();
        _prints.Clear(); _printsLoaded = false;
        return imported;
    }

    internal void ExportDistributionBundle(string path)
    {
        if (_sqlite is null || _sqlitePath is null) throw new InvalidOperationException("No hay un padrón SQLite local para distribuir.");
        string temp = path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            using (var archive = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                foreach (string file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.TopDirectoryOnly))
                {
                    if (string.Equals(Path.GetFullPath(file), Path.GetFullPath(_sqlitePath), StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(Path.GetFullPath(file), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) ||
                        Path.GetFileName(file).Equals("padron-examen.sqlite", StringComparison.OrdinalIgnoreCase) ||
                        Path.GetExtension(file).Equals(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
                    archive.CreateEntryFromFile(file, Path.GetFileName(file), CompressionLevel.Optimal);
                }
                archive.CreateEntryFromFile(_sqlitePath, "padron-examen.sqlite", CompressionLevel.Optimal);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private Candidate ApplyAssignment(Candidate candidate)
    {
        if (_sqlite is not null && Info.Version is 4 or 5 or 6 or 7) return candidate;
        string path = Path.Combine(_distributionPath, candidate.Dni + ".dat");
        if (!File.Exists(path)) return candidate;
        string name = $"distribucion/{candidate.Dni}";
        var assignment = JsonSerializer.Deserialize<Assignment>(Decrypt(name, _key, File.ReadAllBytes(path)), Json);
        return assignment is null ? candidate : candidate with
        { Programa = assignment.Programa, Pabellon = assignment.Pabellon, Aula = assignment.Aula,
          Asiento = assignment.Asiento, Modalidad = assignment.Modalidad };
    }

    internal (string Dni, Print Print) Identify(byte[] image, string? declaredDni)
    {
        if (!string.IsNullOrEmpty(declaredDni)) Find(declaredDni);
        LoadSqlitePrints();
        var matcher = new FingerprintMatcher(LocalMatcherService.Extract(image));
        var scores = _prints.Select(row => (row.Candidate, row.Print, Score: matcher.Match(row.Template))).ToArray();
        var matches = scores.Where(row => row.Print.ProcesoId == Info.ProcesoId && row.Score >= Info.Umbral)
            .OrderByDescending(row => row.Score).ToArray();
        if (matches.Length == 0) throw new InvalidOperationException("La huella no coincide con el padrón de inscritos.");
        var best = matches[0];
        if ((declaredDni is { Length: > 0 } && best.Candidate.Dni != declaredDni) ||
            scores.Any(row => row.Candidate.Dni != best.Candidate.Dni && row.Score >= Info.Umbral))
            throw new InvalidOperationException("La huella presenta una discrepancia de identidad.");
        if (best.Candidate.Incidente || scores.Where(row => row.Candidate.Dni == best.Candidate.Dni &&
                row.Print.ProcesoId != Info.ProcesoId && row.Print.Mano == best.Print.Mano && row.Print.Dedo == best.Print.Dedo)
                .GroupBy(row => row.Print.ProcesoId).Any(group => group.All(row => row.Score < Info.Umbral)))
            throw new InvalidOperationException("La huella requiere revisión del responsable.");
        return (best.Candidate.Dni, best.Print);
    }

    internal bool SaveAttendance(string dni, string channel, Print? print = null, byte[]? capture = null,
        string condition = "verificada", string reason = "")
    {
        if (Find(dni).Incidente)
            throw new InvalidOperationException("El postulante no está habilitado para registrar asistencia.");
        Directory.CreateDirectory(_attendancePath);
        string name = Convert.ToHexString(HMACSHA256.HashData(_resultKey, Encoding.UTF8.GetBytes($"{dni}:{channel}"))) + ".dat";
        string path = Path.Combine(_attendancePath, name);
        if (File.Exists(path))
        {
            if (channel == "biometrica" && capture is { Length: > 0 })
            {
                var previous = JsonSerializer.Deserialize<Attendance>(Decrypt(name, _resultKey, File.ReadAllBytes(path)), Json);
                if (previous is not null)
                {
                    var latest = previous with
                    {
                        Mano = print?.Mano ?? previous.Mano,
                        Dedo = print?.Dedo ?? previous.Dedo,
                        CapturaB64 = Convert.ToBase64String(capture),
                        Condicion = condition,
                        Motivo = reason
                    };
                    WriteAttendance(path, name, latest);
                    SaveLatestAttendanceImage(dni, latest.Mano, capture);
                }
            }
            RecordDuplicateAttendance(dni, channel);
            return false;
        }
        var attendance = new Attendance(Guid.NewGuid(), dni, DateTimeOffset.UtcNow, channel,
            print?.Mano ?? "", print?.Dedo ?? "", capture is null ? null : Convert.ToBase64String(capture),
            Info.Usuario, condition, reason);
        WriteAttendance(path, name, attendance);
        if (capture is not null && channel == "biometrica")
            SaveLatestAttendanceImage(dni, attendance.Mano, capture);
        return true;
    }

    private void WriteAttendance(string path, string name, Attendance attendance)
    {
        string temp = path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            File.WriteAllBytes(temp, Encrypt(name, _resultKey, JsonSerializer.SerializeToUtf8Bytes(attendance, Json)));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private void SaveLatestAttendanceImage(string dni, string hand, byte[] image)
    {
        string directory = Path.Combine(_mediaPath, "huellas-asistencia");
        Directory.CreateDirectory(directory);
        string suffix = hand.Equals("izquierda", StringComparison.OrdinalIgnoreCase) ? "x" :
            hand.Equals("derecha", StringComparison.OrdinalIgnoreCase) ? "" :
            throw new InvalidDataException("La captura no indica si la huella es derecha o izquierda.");
        string fileStem = dni + suffix;
        foreach (var existing in Directory.EnumerateFiles(directory, dni + ".*")) File.Delete(existing);
        foreach (var existing in Directory.EnumerateFiles(directory, dni + "x.*")) File.Delete(existing);
        string legacyDirectory = Path.Combine(directory, dni);
        if (Directory.Exists(legacyDirectory))
        {
            foreach (var existing in Directory.EnumerateFiles(legacyDirectory)) File.Delete(existing);
            if (!Directory.EnumerateFileSystemEntries(legacyDirectory).Any()) Directory.Delete(legacyDirectory);
        }
        File.WriteAllBytes(Path.Combine(directory, fileStem + ".jpg"), EncodeJpeg(image));
    }

    private static byte[] EncodeJpeg(byte[] image)
    {
        var bitmap = new BitmapImage();
        using (var input = new MemoryStream(image))
        {
            bitmap.BeginInit();
            bitmap.StreamSource = input;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();
        }
        var encoder = new JpegBitmapEncoder { QualityLevel = 95 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private string DuplicateAttendanceFile => Path.Combine(_attendancePath, "duplicados.dat");

    private Dictionary<string, int> ReadDuplicateCounts()
    {
        if (!File.Exists(DuplicateAttendanceFile)) return new Dictionary<string, int>();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, int>>(
                Decrypt("duplicados", _resultKey, File.ReadAllBytes(DuplicateAttendanceFile)), Json)
                ?? new Dictionary<string, int>();
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or JsonException or InvalidDataException)
        { return new Dictionary<string, int>(); }
    }

    private void RecordDuplicateAttendance(string dni, string channel)
    {
        var counts = ReadDuplicateCounts();
        string key = $"{dni}:{channel}";
        counts[key] = counts.GetValueOrDefault(key) + 1;
        string temp = DuplicateAttendanceFile + "." + Guid.NewGuid() + ".tmp";
        try
        {
            File.WriteAllBytes(temp, Encrypt("duplicados", _resultKey,
                JsonSerializer.SerializeToUtf8Bytes(counts, Json)));
            File.Move(temp, DuplicateAttendanceFile, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    internal IReadOnlyList<Attendance> GetAttendances()
    {
        if (!Directory.Exists(_attendancePath)) return Array.Empty<Attendance>();
        var rows = new List<Attendance>();
        foreach (string file in Directory.EnumerateFiles(_attendancePath, "*.dat"))
        {
            string name = Path.GetFileName(file);
            try
            {
                var plain = Decrypt(name, _resultKey, File.ReadAllBytes(file));
                var item = JsonSerializer.Deserialize<Attendance>(plain, Json);
                if (item is not null) rows.Add(item);
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or JsonException or InvalidDataException) { }
        }
        return rows.OrderByDescending(row => row.Fecha).ToArray();
    }

    internal IReadOnlyList<Incident> GetIncidents()
    {
        string directory = Path.Combine(Path.GetDirectoryName(_attendancePath)!, "incidentes", Info.PaqueteId.ToString());
        if (!Directory.Exists(directory)) return Array.Empty<Incident>();
        var rows = new List<Incident>();
        foreach (string file in Directory.EnumerateFiles(directory, "*.dat"))
        {
            string name = Path.GetFileName(file);
            try
            {
                var plain = Decrypt(name, _resultKey, File.ReadAllBytes(file));
                var item = JsonSerializer.Deserialize<Incident>(plain, Json);
                if (item is not null) rows.Add(item);
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or JsonException or InvalidDataException) { }
        }
        return rows.OrderByDescending(row => row.Fecha).ToArray();
    }

    internal Incident SaveIncident(string dni, string state, string reason, byte[] capture, string? resultJson = null,
        string hand = "", string finger = "")
    {
        if (!string.IsNullOrWhiteSpace(dni) && Find(dni).Incidente) state = "incidente_identidad";
        string directory = Path.Combine(Path.GetDirectoryName(_attendancePath)!, "incidentes", Info.PaqueteId.ToString());
        Directory.CreateDirectory(directory);
        var incident = new Incident(Guid.NewGuid(), dni, DateTimeOffset.UtcNow, state, reason,
            Info.Usuario, Convert.ToBase64String(capture), resultJson, Mano: hand, Dedo: finger);
        string name = incident.Id + ".dat";
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, Encrypt(name, _resultKey, JsonSerializer.SerializeToUtf8Bytes(incident, Json)));
        return incident;
    }

    internal void UpdateIncident(Guid id, string state, string reason)
    {
        string directory = Path.Combine(Path.GetDirectoryName(_attendancePath)!, "incidentes", Info.PaqueteId.ToString());
        string name = id + ".dat";
        string path = Path.Combine(directory, name);
        if (!File.Exists(path)) throw new InvalidOperationException("El control local no existe.");
        var item = JsonSerializer.Deserialize<Incident>(Decrypt(name, _resultKey, File.ReadAllBytes(path)), Json)
            ?? throw new InvalidDataException("El control local no es válido.");
        item = item with { Estado = state, Motivo = reason };
        File.WriteAllBytes(path, Encrypt(name, _resultKey, JsonSerializer.SerializeToUtf8Bytes(item, Json)));
    }

    internal void ResolveIncident(Guid id, string decision, string reason)
    {
        string directory = Path.Combine(Path.GetDirectoryName(_attendancePath)!, "incidentes", Info.PaqueteId.ToString());
        string name = id + ".dat";
        string path = Path.Combine(directory, name);
        if (!File.Exists(path)) throw new InvalidOperationException("El incidente no existe en este paquete.");
        var item = JsonSerializer.Deserialize<Incident>(Decrypt(name, _resultKey, File.ReadAllBytes(path)), Json)
            ?? throw new InvalidDataException("El incidente local no es válido.");
        item = item with { Resolucion = decision, ResolucionMotivo = reason };
        File.WriteAllBytes(path, Encrypt(name, _resultKey, JsonSerializer.SerializeToUtf8Bytes(item, Json)));
    }

    internal string GetFingerprintImage(Print print)
    {
        if (_sqlite is null || string.IsNullOrWhiteSpace(print.ImagenPath)) return "";
        var bytes = ReadSqlite("SELECT datos FROM imagenes_huellas WHERE ruta = $id", print.ImagenPath, MaxEntry);
        if (bytes is null) return "";
        var image = Info.Version >= 6 ? bytes : Decrypt(print.ImagenPath, _key, bytes);
        SaveMedia($"huellas-inscripcion/{Path.GetFileName(print.ImagenPath)}", image);
        return Convert.ToBase64String(image);
    }

    private void ExportRosterImages()
    {
        if (_sqlite is null) return;
        foreach (string folder in new[] { "fotos", "huellas-inscripcion", "huellas-asistencia" })
            Directory.CreateDirectory(Path.Combine(_mediaPath, folder));
        using (var command = _sqlite.CreateCommand())
        {
            command.CommandText = Info.Version == 3
                ? "SELECT dni, datos FROM postulantes ORDER BY dni"
                : "SELECT dni, foto FROM postulantes ORDER BY dni";
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                string dni = rows.GetString(0);
                var encrypted = rows.IsDBNull(1) ? null : ReadBlob(rows, 1, MaxEntry);
                if (encrypted is null) continue;
                byte[] photo;
                if (Info.Version == 3)
                {
                    var candidate = DecodeCandidate(dni, encrypted);
                    if (string.IsNullOrWhiteSpace(candidate.FotoB64)) continue;
                    photo = Convert.FromBase64String(candidate.FotoB64);
                }
                else photo = Info.Version >= 5 ? encrypted : Decrypt($"fotos/{dni}", _key, encrypted);
                SaveMedia($"fotos/{dni}{ImageExtension(photo)}", photo);
            }
        }
        using (var command = _sqlite.CreateCommand())
        {
            command.CommandText = "SELECT ruta, datos FROM imagenes_huellas ORDER BY ruta";
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                string entry = rows.GetString(0);
                var imageBytes = ReadBlob(rows, 1, MaxEntry);
                var image = Info.Version >= 6 ? imageBytes : Decrypt(entry, _key, imageBytes);
                string file = Path.GetFileName(entry);
                SaveMedia($"huellas-inscripcion/{file}", image);
            }
        }
    }

    private void SaveMedia(string relativePath, byte[] data)
    {
        string root = Path.GetFullPath(_mediaPath) + Path.DirectorySeparatorChar;
        string target = Path.GetFullPath(Path.Combine(_mediaPath, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Ruta de imagen fuera de la carpeta del paquete.");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (!File.Exists(target)) File.WriteAllBytes(target, data);
    }

    private static string ImageExtension(byte[] data) => data.Length >= 3 && data[0] == 0xff && data[1] == 0xd8 && data[2] == 0xff
        ? ".jpg" : data.Length >= 2 && data[0] == (byte)'B' && data[1] == (byte)'M' ? ".bmp" : ".png";

    private Candidate? ReadSqliteCandidate(string dni)
    {
        using var command = _sqlite!.CreateCommand();
        command.CommandText = Info.Version >= 7
            ? "SELECT nombres, proceso, programa, pabellon, aula, incidente, foto, asiento, modalidad FROM postulantes WHERE dni = $id"
            : "SELECT nombres, proceso, programa, pabellon, aula, incidente, foto FROM postulantes WHERE dni = $id";
        command.Parameters.AddWithValue("$id", dni);
        using var rows = command.ExecuteReader();
        if (!rows.Read()) return null;
        var photoBytes = rows.IsDBNull(6) ? null : ReadBlob(rows, 6, MaxEntry);
        string? photo = photoBytes is null ? null : Convert.ToBase64String(
            Info.Version >= 5 ? photoBytes : Decrypt($"fotos/{dni}", _key, photoBytes));
        return new Candidate(dni, rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3),
            rows.GetString(4), photo, rows.GetInt64(5) != 0, Array.Empty<Print>(),
            Info.Version >= 7 && !rows.IsDBNull(7) ? rows.GetString(7) : "",
            Info.Version >= 7 && !rows.IsDBNull(8) ? rows.GetString(8) : "");
    }

    internal void ExportResults(string path)
    {
        var fingerprints = GetAttendances().Where(attendance => attendance.Canal == "biometrica" &&
            attendance.Condicion == "verificada" && !string.IsNullOrWhiteSpace(attendance.CapturaB64)).ToList();
        if (fingerprints.Count == 0)
            throw new InvalidOperationException("TodavÃ­a no hay huellas de examen verificadas para exportar.");
        string temp = path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            using (var archive = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                Write(archive, "paquete", Encoding.ASCII.GetBytes(Info.PaqueteId.ToString()));
                var entries = new List<string>();
                foreach (var attendance in fingerprints)
                {
                    string entry = $"huellas-examen/{attendance.Id}.json";
                    var payload = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        id = attendance.Id, dni = attendance.Dni, fecha = attendance.Fecha,
                        mano = attendance.Mano, dedo = attendance.Dedo, captura_b64 = attendance.CapturaB64
                    }, Json);
                    Write(archive, entry, Encrypt(entry, _resultKey, payload));
                    entries.Add(entry);
                }
                Write(archive, "huellas-examen.json", Encrypt("huellas-examen.json", _resultKey,
                    JsonSerializer.SerializeToUtf8Bytes(entries, Json)));
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private byte[]? ReadSqlite(string query, string id, int limit)
    {
        using var command = _sqlite!.CreateCommand();
        command.CommandText = query;
        command.Parameters.AddWithValue("$id", id);
        using var rows = command.ExecuteReader();
        return rows.Read() ? ReadBlob(rows, 0, limit) : null;
    }

    private static byte[] ReadBlob(SqliteDataReader rows, int column, int limit)
    {
        long length = rows.GetBytes(column, 0, null, 0, 0);
        if (length > limit) throw new InvalidDataException("Registro del padrón demasiado grande.");
        var data = new byte[(int)length];
        rows.GetBytes(column, 0, data, 0, data.Length);
        return data;
    }

    private Candidate DecodeCandidate(string dni, byte[] data)
    {
        var person = Decode<Candidate>($"postulantes/{dni}", data);
        if (!IsDni(dni) || person.Dni != dni) throw new InvalidDataException("Registro de postulante inválido.");
        return person;
    }

    private void LoadSqlitePrints()
    {
        if (_sqlite is null || _printsLoaded) return;
        var rowsData = new List<(string Dni, byte[] Fingerprints, byte[]? LegacyCandidate)>();
        using var command = _sqlite.CreateCommand();
        command.CommandText = Info.Version == 3
            ? "SELECT h.dni, h.datos, p.datos FROM huellas h JOIN postulantes p ON p.dni = h.dni"
            : "SELECT dni, datos, NULL FROM huellas";
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            rowsData.Add((rows.GetString(0), ReadBlob(rows, 1, MaxEntry), rows.IsDBNull(2) ? null : ReadBlob(rows, 2, MaxEntry)));
        }
        var prints = new List<(Candidate, Print, FingerprintTemplate)>();
        foreach (var item in rowsData)
        {
            string dni = item.Dni;
            var person = item.LegacyCandidate is null ? Find(dni) : DecodeCandidate(dni, item.LegacyCandidate);
            var candidate = person with { FotoB64 = null, Huellas = Array.Empty<Print>() };
            foreach (var print in DecodePrints(dni, item.Fingerprints))
                prints.Add((candidate, print, LocalMatcherService.FromBase64(print.PlantillaB64)));
        }
        _prints.AddRange(prints);
        _printsLoaded = true;
    }

    private T ReadRoster<T>(string name) => Decode<T>(name, Read(_archive!, name, MaxEntry));

    private T Decode<T>(string name, byte[]? data) => JsonSerializer.Deserialize<T>(
        Decrypt(name, _key, data ?? throw new InvalidDataException("Falta un registro en el padrón.")), Json)
        ?? throw new InvalidDataException("El paquete no contiene datos válidos.");

    private Print[] DecodePrints(string dni, byte[] data) => JsonSerializer.Deserialize<Print[]>(
        Info.Version >= 6 ? data : Decrypt($"huellas/{dni}", _key, data), Json)
        ?? throw new InvalidDataException("El paquete no contiene huellas válidas.");

    private static byte[] Read(ZipArchive archive, string name, int limit)
    {
        var entry = archive.GetEntry(name);
        if (entry is null || entry.Length > limit) throw new InvalidDataException("Entrada de paquete inválida.");
        using var stream = entry.Open();
        var data = new byte[(int)entry.Length];
        stream.ReadExactly(data);
        return data;
    }

    private static void Write(ZipArchive archive, string name, byte[] data)
    {
        using var stream = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
        stream.Write(data);
    }

    private static byte[] Encrypt(string name, byte[] key, byte[] data)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(data);
        var compressed = buffer.ToArray();
        var envelope = new byte[12 + compressed.Length + 16];
        RandomNumberGenerator.Fill(envelope.AsSpan(0, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(envelope.AsSpan(0, 12), compressed, envelope.AsSpan(12, compressed.Length),
            envelope.AsSpan(12 + compressed.Length, 16), Encoding.UTF8.GetBytes(name));
        return envelope;
    }

    private static byte[] Decrypt(string name, byte[] key, byte[] data)
    {
        if (data.Length < 28 || data.Length > MaxEntry) throw new InvalidDataException("Entrada de paquete inválida.");
        var compressed = new byte[data.Length - 28];
        using (var aes = new AesGcm(key, 16))
            aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(12, compressed.Length), data.AsSpan(data.Length - 16),
                compressed, Encoding.UTF8.GetBytes(name));
        using var gzip = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress);
        using var buffer = new MemoryStream();
        byte[] block = new byte[8192];
        int read;
        while ((read = gzip.Read(block, 0, block.Length)) > 0)
        {
            if (buffer.Length + read > MaxEntry) throw new InvalidDataException("Entrada de paquete demasiado grande.");
            buffer.Write(block, 0, read);
        }
        return buffer.ToArray();
    }

    public void Dispose()
    {
        _archive?.Dispose();
        _sqlite?.Dispose();
        if (_key is not null) CryptographicOperations.ZeroMemory(_key);
        if (_resultKey is not null) CryptographicOperations.ZeroMemory(_resultKey);
    }
}
