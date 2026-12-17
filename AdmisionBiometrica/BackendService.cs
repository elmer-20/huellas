using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace AdmisionBiometrica;

/// <summary>
/// Cliente HTTP para la API biométrica v2 (FastAPI multi-tenant, puerto 8080),
/// la API de Admisión (Laravel) y el servicio institucional de fotos.
///
/// Las respuestas de la v2 se adaptan a las mismas formas JSON que consumía
/// la UI con la v1, de modo que las vistas no requieren cambios.
/// </summary>
public partial class BackendService : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _apiKey;

    private readonly Dictionary<int, string> _nombresProcesos = new();

    // Tareas de importación en background (locales, contra /v2/enroll)
    private readonly ConcurrentDictionary<string, ImportTask> _importTasks = new();

    // Laravel API (autenticación y datos de postulantes)
    private static readonly HttpClient _httpAdmision = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    private const string ADMISION_URL = "https://inscripciones.admision.unap.edu.pe";
    private string? _authToken;

    // API de fotos institucional
    private static readonly HttpClient _httpFotos = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    private static readonly string FOTOS_URL = ResolveFotosApiUrl();
    private static readonly object _photoPrivateKeySync = new();
    private RSA? _photoPrivateKey;
    private string? _photoKeyAccount;

    public void SetAuthToken(string token) => _authToken = token;

    public BackendService(string? baseUrl = null, HttpMessageHandler? handler = null)
    {
        _baseUrl = baseUrl?.TrimEnd('/') ?? ResolveApiUrl();
        _apiKey = Environment.GetEnvironmentVariable("BIOMETRIC_DESKTOP_API_KEY")?.Trim() ?? "";
        _http = new HttpClient(new DesktopCredentialsHandler(this,
            handler ?? new HttpClientHandler { AllowAutoRedirect = false })) { Timeout = TimeSpan.FromSeconds(60) };
    }

    internal static string ResolveApiUrl() =>
        (Environment.GetEnvironmentVariable("BIOMETRIC_API_URL") ?? ReadBundledApiUrl()
            ?? "http://127.0.0.1:8080").TrimEnd('/');

    private static string ResolveFotosApiUrl()
    {
        var configured = Environment.GetEnvironmentVariable("FOTOS_API_URL")?.Trim();
        if (string.IsNullOrWhiteSpace(configured))
        {
            var path = Path.Combine(AppContext.BaseDirectory, "conexion.json");
            if (File.Exists(path))
            {
                using var config = JsonDocument.Parse(File.ReadAllText(path));
                if (config.RootElement.TryGetProperty("fotos_api_url", out var value))
                    configured = value.GetString();
            }
        }
        var url = (configured ?? "https://biometrico.unap.edu.pe/biometrico/fotos-api").TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidDataException("La URL de la API de fotos debe ser HTTPS y no incluir credenciales.");
        return url;
    }

    private HttpRequestMessage CreatePhotoRequest(HttpMethod method, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(_authToken))
            throw new InvalidOperationException("No hay sesión institucional activa. Inicie sesión nuevamente para acceder a las fotos.");
        var request = new HttpRequestMessage(method, $"{FOTOS_URL}/{relativePath.TrimStart('/')}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _authToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private static async Task<string> ReadPhotoApiErrorAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        string detail = body;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("detail", out var d)) detail = d.ToString();
            else if (root.TryGetProperty("message", out var m)) detail = m.ToString();
            else if (root.TryGetProperty("error", out var e)) detail = e.ToString();
        }
        catch { }
        return response.StatusCode switch
        {
            System.Net.HttpStatusCode.Unauthorized => "La sesión institucional venció o el token no es válido. Inicie sesión nuevamente.",
            System.Net.HttpStatusCode.Forbidden => "Su rol o la política de acceso no permiten esta operación de fotos.",
            _ => $"API de fotos respondió HTTP {(int)response.StatusCode}: {detail}"
        };
    }

    private static string? ReadBundledApiUrl()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "conexion.json");
        if (!File.Exists(path)) return null;
        using var config = JsonDocument.Parse(File.ReadAllText(path));
        var url = config.RootElement.GetProperty("api_url").GetString();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            throw new InvalidDataException("La dirección del servidor del paquete de escritorio no es válida.");
        return uri.AbsoluteUri;
    }

    private void AddDesktopKey(HttpRequestHeaders headers)
    {
        if (_apiKey.Length > 0)
            headers.Add("X-API-Key", _apiKey);
        else if (App.HasExamSession)
            headers.Add("X-Desktop-Session", App.ExamToken);
    }

    private sealed class DesktopCredentialsHandler(BackendService backend, HttpMessageHandler inner)
        : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            if (backend._apiKey.Length == 0 && !App.HasExamSession && App.AuthToken.Length > 0
                && !(request.RequestUri?.AbsolutePath.EndsWith("/v2/exam/login", StringComparison.Ordinal) ?? false))
                await backend.EnsureExamSessionAsync();
            backend.AddDesktopKey(request.Headers);
            return await base.SendAsync(request, cancellation);
        }
    }

    private sealed class ImportTask
    {
        public int Total;
        public volatile int Procesados;
        public volatile int Errores;
        public volatile bool Completed;
        public System.Collections.Concurrent.ConcurrentQueue<object> Detalles = new();
        public System.Threading.CancellationTokenSource Cts = new();
        public volatile bool Paused;
        public int ChunkSize = 25;
        public int TotalHuellas;
        public int Subidas, Omitidas, Fallidas;
        public bool Cancelled;
        public string? FatalError;
        public string? ImportToken;
    }

    public void PauseImportTask(string taskId, bool pause)
    {
        if (_importTasks.TryGetValue(taskId, out var t)) t.Paused = pause;
    }

    public void CancelImportTask(string taskId)
    {
        if (_importTasks.TryGetValue(taskId, out var t)) try { t.Cts.Cancel(); } catch { }
    }

    // ===== Autenticación (Laravel Sanctum) =====

    public class LoginResult
    {
        public bool Success { get; set; }
        public string Token { get; set; } = "";
        public string Nombre { get; set; } = "";
        public string Email { get; set; } = "";
        public int IdRol { get; set; }
        public string Foto { get; set; } = "";
        public string Error { get; set; } = "";
    }

    public async Task<LoginResult> LoginAsync(string email, string password)
    {
        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(email), "email");
            form.Add(new StringContent(password), "password");

            _httpAdmision.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            App.ExamToken = "";
            using var resp = await SendExamLoginAsync(form);
            var body = await resp.Content.ReadAsStringAsync();

            if (!resp.IsSuccessStatusCode)
            {
                return new LoginResult
                {
                    Success = false,
                    Error = ExtraerError(body, (int)resp.StatusCode, incluirCodigo: false)
                };
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (!root.GetProperty("status").GetBoolean())
                return new LoginResult { Success = false, Error = "Admisión no pudo iniciar sesión con ese correo y contraseña." };

            var data = root.GetProperty("data");
            var token = root.GetProperty("token").GetString() ?? "";
            var examToken = root.TryGetProperty("exam_token", out var et) ? et.GetString() ?? "" : "";
            App.ExamToken = examToken;
            if (string.IsNullOrWhiteSpace(token))
                return new LoginResult { Success = false, Error = "El servidor no devolvió un token de acceso válido" };

            return new LoginResult
            {
                Success = true,
                Token = token,
                Nombre = data.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "",
                Email = data.TryGetProperty("email", out var em) ? em.GetString() ?? "" : "",
                IdRol = data.TryGetProperty("id_rol", out var rol) && int.TryParse(rol.ToString(), out var idRol)
                    ? idRol : 0,
                Foto = data.TryGetProperty("foto", out var foto) ? foto.GetString() ?? "" : ""
            };
        }
        catch (HttpRequestException ex)
        {
            return new LoginResult { Success = false, Error = $"No se pudo conectar al servidor: {ex.Message}" };
        }
        catch (Exception ex)
        {
            return new LoginResult { Success = false, Error = $"Error inesperado: {ex.Message}" };
        }
    }

    // ===== Postulante (Laravel API con Sanctum) =====

    public async Task<string> GetPostulantePagoAsync(string dni, int proceso)
    {
        var req = new HttpRequestMessage(HttpMethod.Get,
            $"{ADMISION_URL}/api/get-postulante-pago/{dni}/{proceso}");

        if (!string.IsNullOrEmpty(_authToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _authToken);

        var resp = await _httpAdmision.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();

        if (!resp.IsSuccessStatusCode)
            throw new Exception($"Error al consultar postulante: {body}");

        return body;
    }

    // ===== Health =====

    public async Task<bool> HealthAsync()
    {
        try
        {
            var resp = await _http.GetAsync($"{_baseUrl}/health");
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Health check failed: {ex.Message}");
            return false;
        }
    }

    // ===== Enroll (padrón, sin proceso) =====

    public async Task<string> EnrollAsync(
        string? documento,
        byte[] huellaDerecha,
        byte[] huellaIzquierda,
        int dpi = 500)
    {
        var processId = ActiveProcess.Required.Id;
        var der = await EnrollV2Async(documento, "derecha", huellaDerecha, processId);
        var izq = await EnrollV2Async(documento, "izquierda", huellaIzquierda, processId);

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = GetInt(der, "persona_id"),
            ["documento"] = documento,
            ["message"] = "Postulante enrolado correctamente",
        });
    }

    // ===== Identify (1:N global) =====

    public async Task<string> IdentifyAsync(
        byte[] huella,
        string mano = "derecha",
        double threshold = 40.0,
        int dpi = 500)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("global"), "alcance");
        if (!string.IsNullOrEmpty(mano))
            form.Add(new StringContent(mano), "mano");
        form.Add(new StringContent(threshold.ToString(CultureInfo.InvariantCulture)), "threshold");
        form.Add(CreateFileContent(huella, "image/png"), "huella", "huella.png");

        var body = await PostFormAsync($"{_baseUrl}/v2/verify-1n", form);
        var json = JsonDocument.Parse(body).RootElement;

        var matched = json.GetProperty("matched").GetBoolean();
        var result = new Dictionary<string, object?>
        {
            ["matched"] = matched,
            ["postulante_id"] = matched ? json.GetProperty("persona_id").GetInt32() : null,
            ["documento"] = null as string,
            ["score"] = json.GetProperty("score").GetDouble(),
        };

        if (matched)
        {
            var cands = json.GetProperty("candidatos");
            if (cands.GetArrayLength() > 0)
                result["documento"] = GetStr(cands[0], "documento");
        }
        else
        {
            result["message"] = "No se encontró coincidencia";
        }

        return JsonSerializer.Serialize(result);
    }

    // ===== Compare images (1:1) =====

    public async Task<string> CompareImagesAsync(
        byte[] image1, byte[] image2, int dpi = 500, double threshold = 40.0)
    {
        using var form = new MultipartFormDataContent();
        form.Add(CreateFileContent(image1, "image/png"), "image1", "huella1.png");
        form.Add(CreateFileContent(image2, "image/png"), "image2", "huella2.png");
        form.Add(new StringContent(threshold.ToString(CultureInfo.InvariantCulture)), "threshold");

        var body = await PostFormAsync($"{_baseUrl}/v2/compare-images", form);
        var json = JsonDocument.Parse(body).RootElement;

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["matched"] = json.GetProperty("matched").GetBoolean(),
            ["score"] = json.GetProperty("score").GetDouble(),
        });
    }

    // ===== Verify (1:1 contra una persona) =====

    public async Task<string> VerifyAsync(
        int postulanteId,
        byte[] huella,
        string mano = "derecha",
        int dpi = 500)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(postulanteId.ToString(CultureInfo.InvariantCulture)), "persona_id");
        form.Add(new StringContent(mano), "mano");
        form.Add(new StringContent("indice"), "dedo");
        form.Add(CreateFileContent(huella, "image/png"), "huella", "huella.png");

        var body = await PostFormAsync($"{_baseUrl}/v2/verify-11", form);
        var json = JsonDocument.Parse(body).RootElement;

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["postulante_id"] = postulanteId,
            ["mano"] = mano,
            ["matched"] = json.GetProperty("matched").GetBoolean(),
            ["score"] = json.GetProperty("score").GetDouble(),
        });
    }

    // ===== Import folder (solo admin, contra /v2/enroll con proceso/dedo) =====

    public Task<string> ImportFolderAsync(string folderPath, int? procesoId = null, string dedo = "indice", int dpi = 500, string? etapa = null, bool bloquear = true, bool observar = true, int workers = 4, bool omitirExistentes = true)
    {
        if (App.UserRol != 1)
            throw new Exception("Solo administradores pueden importar");
        if (!Directory.Exists(folderPath))
            throw new Exception($"La carpeta no existe: {folderPath}");

        var (derechos, izquierdos) = FingerprintImportFiles.Read(folderPath);

        var dnis = derechos.Keys.Concat(izquierdos.Keys).Distinct().ToList();
        if (dnis.Count == 0)
            throw new Exception("No se encontraron imágenes de huellas en la carpeta");

        var task = new ImportTask { Total = dnis.Count, TotalHuellas = derechos.Count + izquierdos.Count,
            ImportToken = string.IsNullOrWhiteSpace(App.ExamToken) ? null : App.ExamToken };
        var taskId = Guid.NewGuid().ToString("N");
        _importTasks[taskId] = task;

        _ = Task.Run(() => RunImport(task, dnis, derechos, izquierdos, procesoId, dedo, etapa, bloquear, observar, Math.Min(Math.Max(1, workers), 8), omitirExistentes));

        return Task.FromResult(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["task_id"] = taskId,
            ["status"] = "started",
            ["total"] = dnis.Count,
            ["message"] = $"Importando {dnis.Count} postulantes en background",
        }));
    }

    private async Task RunImport(
        ImportTask task,
        List<string> dnis,
        Dictionary<string, string> derechos,
        Dictionary<string, string> izquierdos,
        int? procesoId, string dedo, string? etapa = null, bool bloquear = true, bool observar = true, int workers = 4, bool omitirExistentes = true)
    {
        int? procesoV2 = null;
        try { if (procesoId.HasValue) procesoV2 = await ResolverProcesoV2Async(procesoId.Value); } catch { procesoV2 = null; }
        // Solo huellas: sin consulta de nombres (se actualizan con Postulantes → Actualizar datos)
        // Por partes (chunks): pausa/detención entre partes, respiro al servidor
        task.ChunkSize = 25;
        try
        {
            if (procesoId.HasValue && !procesoV2.HasValue)
                throw new Exception("No se pudo resolver el proceso seleccionado. No se subirán huellas sin proceso.");
            using var sem = new SemaphoreSlim(Math.Min(Math.Max(1, workers), 8));
            var token = task.Cts.Token;
            for (int i = 0; i < dnis.Count; i += task.ChunkSize)
            {
                token.ThrowIfCancellationRequested();
                while (task.Paused) await Task.Delay(300, token);
                var chunk = dnis.Skip(i).Take(task.ChunkSize).ToList();
                var jobs = chunk.Select(async dni =>
                {
                    await sem.WaitAsync(token);
                    try
                    {
                        await ImportOneDniAsync(task, dni, derechos, izquierdos, procesoV2, dedo, etapa, bloquear, observar, omitirExistentes);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) when (ex.Message.Contains("HTTP 401") || ex.Message.Contains("HTTP 403")) { throw; }
                    catch (Exception ex)
                    {
                        task.Detalles.Enqueue(new Dictionary<string, object?> { ["dni"] = dni, ["mano"] = "-", ["estado"] = "error", ["detalle"] = "Import fatal: " + ex.Message });
                        System.Threading.Interlocked.Increment(ref task.Errores);
                    }
                    finally { sem.Release(); }
                });
                await Task.WhenAll(jobs);
                await Task.Delay(400, token);
            }
        }
        catch (OperationCanceledException)
        {
            task.Cancelled = true;
            task.Detalles.Enqueue(new Dictionary<string, object?> { ["dni"] = "-", ["mano"] = "-", ["estado"] = "detenido", ["detalle"] = "Detenido por el usuario" });
        }
        catch (Exception ex)
        {
            task.FatalError = ex.Message;
            task.Detalles.Enqueue(new Dictionary<string, object?> { ["dni"] = "-", ["mano"] = "-", ["estado"] = "error", ["detalle"] = "Import fatal: " + ex.Message });
        }
        finally { task.Completed = true; }
    }

    private async Task ImportOneDniAsync(
        ImportTask task,
        string dni,
        Dictionary<string, string> derechos,
        Dictionary<string, string> izquierdos,
        int? procesoV2, string dedo, string? etapa, bool bloquear, bool observar, bool omitirExistentes = true)
    {
        {
            bool okAlguna = false;
            bool falloAlguna = false;
            // Pre-chequeo: no resubir lo ya importado (misma mano/dedo/proceso/etapa)
            var existentes = new System.Collections.Generic.HashSet<string>();
            try
            {
                var regJson = await GetRegistrosAsync(dni, task.Cts.Token, incluirNombresProcesos: false, importToken: task.ImportToken);
                var regDoc = JsonDocument.Parse(regJson).RootElement;
                if (regDoc.TryGetProperty("data", out var rd) && rd.ValueKind == JsonValueKind.Array)
                    foreach (var r in rd.EnumerateArray())
                    {
                        string m = r.TryGetProperty("mano", out var mv) ? mv.GetString() ?? "" : "";
                        string d2 = r.TryGetProperty("dedo", out var dv) ? dv.GetString() ?? "" : "";
                        int p = r.TryGetProperty("id_proceso", out var pv) && pv.ValueKind == JsonValueKind.Number ? pv.GetInt32() : 0;
                        string e2 = r.TryGetProperty("etapa", out var ev) ? ev.GetString() ?? "" : "";
                        existentes.Add($"{m}|{d2}|{p}|{e2}");
                    }
            } catch (OperationCanceledException) { throw; }
            string EtapaNorm(string? s) => (s ?? "").Trim();
            bool YaExiste(string mano) => omitirExistentes && existentes.Contains($"{mano}|{dedo}|{procesoV2 ?? 0}|{EtapaNorm(etapa)}");
            if (derechos.TryGetValue(dni, out var derPath))
            {
                if (YaExiste("derecha"))
                {
                    task.Detalles.Enqueue(new Dictionary<string, object?> { ["dni"] = dni, ["mano"] = "derecha", ["estado"] = "omitido", ["detalle"] = "ya importada" });
                    okAlguna = true;
                    System.Threading.Interlocked.Increment(ref task.Omitidas);
                }
                else try
                {
                    var r = await EnrollV2Async(dni, "derecha", await File.ReadAllBytesAsync(derPath, task.Cts.Token), procesoV2, etapa, dedo, bloquear, observar, cancellation: task.Cts.Token, importToken: task.ImportToken);
                    string est = r.TryGetProperty("huellas", out var hh) && hh.ValueKind == JsonValueKind.Array && hh.GetArrayLength() > 0 ? GetStr(hh[0], "estado_consistencia") : GetStr(r, "estado");
                    task.Detalles.Enqueue(new Dictionary<string, object?> { ["dni"] = dni, ["mano"] = "derecha", ["estado"] = "ok", ["detalle"] = est });
                    okAlguna = true;
                    System.Threading.Interlocked.Increment(ref task.Subidas);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    falloAlguna = true;
                    System.Threading.Interlocked.Increment(ref task.Fallidas);
                    task.Detalles.Enqueue(new Dictionary<string, object?> { ["dni"] = dni, ["mano"] = "derecha", ["estado"] = ex.Message.Contains("409") ? "duplicado" : "error", ["detalle"] = ex.Message });
                    System.Diagnostics.Debug.WriteLine($"Import DNI {dni} der: {ex.Message}");
                }
            }
            if (izquierdos.TryGetValue(dni, out var izqPath))
            {
                if (YaExiste("izquierda"))
                {
                    task.Detalles.Enqueue(new Dictionary<string, object?> { ["dni"] = dni, ["mano"] = "izquierda", ["estado"] = "omitido", ["detalle"] = "ya importada" });
                    okAlguna = true;
                    System.Threading.Interlocked.Increment(ref task.Omitidas);
                }
                else try
                {
                    var r2 = await EnrollV2Async(dni, "izquierda", await File.ReadAllBytesAsync(izqPath, task.Cts.Token), procesoV2, etapa, dedo, bloquear, observar, cancellation: task.Cts.Token, importToken: task.ImportToken);
                    string est2 = r2.TryGetProperty("huellas", out var hh2) && hh2.ValueKind == JsonValueKind.Array && hh2.GetArrayLength() > 0 ? GetStr(hh2[0], "estado_consistencia") : GetStr(r2, "estado");
                    task.Detalles.Enqueue(new Dictionary<string, object?> { ["dni"] = dni, ["mano"] = "izquierda", ["estado"] = "ok", ["detalle"] = est2 });
                    okAlguna = true;
                    System.Threading.Interlocked.Increment(ref task.Subidas);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    falloAlguna = true;
                    System.Threading.Interlocked.Increment(ref task.Fallidas);
                    task.Detalles.Enqueue(new Dictionary<string, object?> { ["dni"] = dni, ["mano"] = "izquierda", ["estado"] = ex.Message.Contains("409") ? "duplicado" : "error", ["detalle"] = ex.Message });
                    System.Diagnostics.Debug.WriteLine($"Import DNI {dni} izq: {ex.Message}");
                }
            }
            System.Threading.Interlocked.Increment(ref task.Procesados);
            if (falloAlguna || !okAlguna) System.Threading.Interlocked.Increment(ref task.Errores);
        }
    }

    public Task<string> GetImportStatusAsync(string taskId)
    {
        if (!_importTasks.TryGetValue(taskId, out var task))
            throw new Exception("Task ID no encontrado");

        return Task.FromResult(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["task_id"] = taskId,
            ["status"] = task.Cancelled ? "cancelled" : task.Completed ? "completed" : "running",
            ["total"] = task.Total,
            ["procesados"] = task.Procesados,
            ["errores"] = task.Errores,
            ["total_huellas"] = task.TotalHuellas,
            ["subidas"] = task.Subidas,
            ["omitidas"] = task.Omitidas,
            ["fallidas"] = task.Fallidas,
            ["error_fatal"] = task.FatalError,
            ["detalles"] = task.Detalles.ToList(),
        }));
    }

    // ===== Listar personas =====

    public async Task<string> GetPostulantesAsync(int limit = 100, int offset = 0)
    {
        var body = await GetStringAsync($"{_baseUrl}/v2/persons?limit={limit}&offset={offset}");
        var json = JsonDocument.Parse(body).RootElement;

        var data = new List<object>();
        foreach (var p in json.GetProperty("data").EnumerateArray())
        {
            data.Add(new Dictionary<string, object?>
            {
                ["id"] = GetInt(p, "id"),
                ["documento"] = GetStr(p, "documento"),
                ["nombres"] = GetStr(p, "nombres"),
                ["apellidos"] = GetStr(p, "apellidos"),
                ["fecha_registro"] = GetStr(p, "fecha_creacion"),
            });
        }

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["total"] = GetInt(json, "total"),
            ["limit"] = limit,
            ["offset"] = offset,
            ["data"] = data,
        });
    }

    public async Task<string> GetPostulantesPorProcesoAsync(int procesoId, int limit = 100, int offset = 0)
    {
        return await GetStringAsync($"{_baseUrl}/v2/processes/{procesoId}/postulantes?limit={limit}&offset={offset}");
    }

    // ===== Fotos institucionales =====

    public sealed class FotoRecord
    {
        public int Id { get; set; }
        public string EstudianteDni { get; set; } = "";
        public int IdConvocatoria { get; set; }
    }

    public async Task RegisterPhotoPublicKeyAsync(string account, string password, string token)
    {
        _authToken = token;
        var privateKeyPath = Services.DesktopStorage.PhotoPrivateKeyPath(account);
        var rsa = RSA.Create();
        if (File.Exists(privateKeyPath))
        {
            var privateBytes = Services.DesktopStorage.LoadProtectedPhotoPrivateKey(account);
            try { rsa.ImportPkcs8PrivateKey(privateBytes, out _); }
            finally { CryptographicOperations.ZeroMemory(privateBytes); }
        }
        else
        {
            rsa.KeySize = 3072;
            var privateBytes = rsa.ExportPkcs8PrivateKey();
            try { Services.DesktopStorage.SaveProtectedPhotoPrivateKey(account, privateBytes); }
            finally { CryptographicOperations.ZeroMemory(privateBytes); }
        }
        if (rsa.KeySize != 3072)
        {
            rsa.Dispose();
            throw new InvalidDataException("La clave privada local de fotos debe ser RSA de 3072 bits.");
        }

        var payload = JsonSerializer.Serialize(new { password, public_key = rsa.ExportSubjectPublicKeyInfoPem() });
        try
        {
            using var request = CreatePhotoRequest(HttpMethod.Put, "/usuarios/clave-publica");
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await _httpFotos.SendAsync(request);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(await ReadPhotoApiErrorAsync(response));
        }
        catch
        {
            rsa.Dispose();
            throw;
        }
        _photoPrivateKey?.Dispose();
        _photoPrivateKey = rsa;
        _photoKeyAccount = account;
    }

    private RSA GetPhotoPrivateKey()
    {
        var account = App.UserEmail;
        if (string.IsNullOrWhiteSpace(account))
            throw new InvalidOperationException("No se identificó la cuenta institucional para descifrar fotos.");
        if (_photoPrivateKey != null && string.Equals(_photoKeyAccount, account, StringComparison.OrdinalIgnoreCase))
            return _photoPrivateKey;
        _photoPrivateKey?.Dispose();
        var privateBytes = Services.DesktopStorage.LoadProtectedPhotoPrivateKey(account);
        var rsa = RSA.Create();
        try { rsa.ImportPkcs8PrivateKey(privateBytes, out _); }
        finally { CryptographicOperations.ZeroMemory(privateBytes); }
        _photoPrivateKey = rsa;
        _photoKeyAccount = account;
        return rsa;
    }

    public async Task<string> UploadFotoAsync(string nroDoc, int idConvocatoria, byte[] foto)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(nroDoc), "nro_doc");
        form.Add(new StringContent(idConvocatoria.ToString(CultureInfo.InvariantCulture)), "id_convocatoria");
        form.Add(CreateFileContent(foto, "image/jpeg"), "foto", "foto.jpg");

        using var request = CreatePhotoRequest(HttpMethod.Post, "/fotos");
        request.Content = form;
        using var response = await _httpFotos.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadPhotoApiErrorAsync(response));
        return body;
    }

    public async Task<bool> DeleteFotoAsync(int id)
    {
        if (App.UserRol != 1)
            throw new InvalidOperationException("Solo el rol institucional 1 puede eliminar fotos.");
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id), "Se requiere el ID real de la foto.");
        using var request = CreatePhotoRequest(HttpMethod.Delete, $"/fotos/{id}");
        using var response = await _httpFotos.SendAsync(request);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadPhotoApiErrorAsync(response));
        return true;
    }

    public async Task<List<FotoRecord>> GetFotosAsync(string dni)
    {
        using var request = CreatePhotoRequest(HttpMethod.Get, $"/fotos?dni={Uri.EscapeDataString(dni)}");
        using var response = await _httpFotos.SendAsync(request);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadPhotoApiErrorAsync(response));
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("La API de fotos devolvió un listado con formato inesperado.");
        var records = new List<FotoRecord>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var id) || !id.TryGetInt32(out var fotoId) || fotoId <= 0) continue;
            records.Add(new FotoRecord
            {
                Id = fotoId,
                EstudianteDni = item.TryGetProperty("estudiante_dni", out var dniProp) ? dniProp.ToString() : "",
                IdConvocatoria = item.TryGetProperty("id_convocatoria", out var proceso) && proceso.TryGetInt32(out var procesoId) ? procesoId : 0
            });
        }
        // La pantalla de registro muestra la foto del proceso más reciente primero.
        return records.OrderByDescending(record => record.Id).ToList();
    }

    public async Task<byte[]?> GetFotoAsync(string dni, int? idProceso = null)
    {
        if (!App.PhotoPublicKeyRegistered)
            throw new InvalidOperationException("La clave pública de fotos no se pudo registrar en esta sesión. Cierre sesión e inténtelo nuevamente.");
        var photoPath = $"/fotos/jpg/{Uri.EscapeDataString(dni)}";
        if (idProceso is > 0)
            photoPath += $"?id_proceso={idProceso.Value.ToString(CultureInfo.InvariantCulture)}";
        using var request = CreatePhotoRequest(HttpMethod.Get, photoPath);
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/jpeg"));
        using var response = await _httpFotos.SendAsync(request);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException(await ReadPhotoApiErrorAsync(response));
        var responseType = response.Content.Headers.ContentType?.MediaType;
        if (responseType == "image/jpeg")
            return await response.Content.ReadAsByteArrayAsync();
        if (responseType != "application/json")
            throw new InvalidDataException("La API de fotos devolvió un formato inesperado.");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        var algorithm = root.GetProperty("algorithm").GetString();
        if (algorithm != "RSA-OAEP-256+A256GCM")
            throw new InvalidDataException($"Algoritmo de cifrado de foto no compatible: {algorithm ?? "sin indicar"}.");
        if (root.GetProperty("content_type").GetString() != "image/jpeg")
            throw new InvalidDataException("La API de fotos no devolvió una imagen JPEG.");

        var encryptedKey = Convert.FromBase64String(root.GetProperty("encrypted_key").GetString() ?? "");
        var nonce = Convert.FromBase64String(root.GetProperty("nonce").GetString() ?? "");
        var encryptedImage = Convert.FromBase64String(root.GetProperty("ciphertext").GetString() ?? "");
        var privateKey = GetPhotoPrivateKey();
        byte[] aesKey;
        lock (_photoPrivateKeySync)
            aesKey = privateKey.Decrypt(encryptedKey, RSAEncryptionPadding.OaepSHA256);
        try
        {
            if (aesKey.Length != 32 || nonce.Length != 12 || encryptedImage.Length < 16)
                throw new InvalidDataException("El sobre cifrado de foto tiene longitudes no válidas.");
            var cipherLength = encryptedImage.Length - 16;
            var plaintext = new byte[cipherLength];
            using var aes = new AesGcm(aesKey, 16);
            aes.Decrypt(nonce, encryptedImage.AsSpan(0, cipherLength), encryptedImage.AsSpan(cipherLength, 16), plaintext);
            return plaintext;
        }
        finally { CryptographicOperations.ZeroMemory(aesKey); }
    }

    // ===== Procesos (Laravel) — sincronizado con /api/get-procesos =====

    public async Task<string> GetProcesosAsync(bool sincronizar = true)
    {
        // Intentar endpoint primario /api/get-procesos (formato {res:[{id,nombre}]})
        // y sincronizar automáticamente los procesos faltantes en v2
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"{ADMISION_URL}/api/get-procesos");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            var resp = await _httpAdmision.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync();
                // Sincronizar en background con v2 (no bloquea la UI)
                if (sincronizar)
                    _ = Task.Run(async () => { try { await SyncProcesosConV2Async(body); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Error al sincronizar procesos: {ex.Message}"); } });
                return body;
            }
        }
        catch { }
        // Fallback al endpoint anterior
        var req2 = new HttpRequestMessage(HttpMethod.Get, $"{ADMISION_URL}/api/get-select-procesos");
        var resp2 = await _httpAdmision.SendAsync(req2);
        var fallbackBody = await resp2.Content.ReadAsStringAsync();
        if (!resp2.IsSuccessStatusCode) throw new Exception(ExtraerError(fallbackBody, (int)resp2.StatusCode));
        if (sincronizar)
            _ = Task.Run(async () => { try { await SyncProcesosConV2Async(fallbackBody); } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Error al sincronizar procesos: {ex.Message}"); } });
        return fallbackBody;
    }

    // ===== Procesos del tenant (v2) — solo los registrados para este inquilino =====

    public async Task<string> GetProcesosV2Async()
    {
        return await GetStringAsync($"{_baseUrl}/v2/processes");
    }

    public async Task<string> CreateProcesoV2Async(string codigo, string nombre, string estado = "activo")
    {
        var payload = JsonSerializer.Serialize(new { codigo, nombre, estado });
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        var resp = await _http.PostAsync($"{_baseUrl}/v2/processes", content);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new Exception(ExtraerError(body, (int)resp.StatusCode));
        return body;
    }

    public async Task<string> UpdateProcesoV2Async(int id, string? nombre = null, string? estado = null)
    {
        var payload = JsonSerializer.Serialize(new { nombre, estado });
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        var resp = await _http.PutAsync($"{_baseUrl}/v2/processes/{id}", content);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new Exception(ExtraerError(body, (int)resp.StatusCode));
        return body;
    }

    public async Task<string> GetTenantConfigAsync()
    {
        return await GetStringAsync($"{_baseUrl}/v2/tenant/config");
    }

    public async Task<string> UpdateTenantConfigAsync(Dictionary<string, object> cfg)
    {
        var payload = JsonSerializer.Serialize(cfg);
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        var resp = await _http.PutAsync($"{_baseUrl}/v2/tenant/config", content);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new Exception(ExtraerError(body, (int)resp.StatusCode));
        return body;
    }

    public async Task<bool> PersonaTieneObservadasAsync(int personaId)
    {
        try
        {
            var json = await GetStringAsync($"{_baseUrl}/v2/persons/{personaId}");
            var doc = JsonDocument.Parse(json).RootElement;
            if (!doc.TryGetProperty("huellas", out var huellas) || huellas.ValueKind != JsonValueKind.Array) return false;
            foreach (var h in huellas.EnumerateArray())
                if (h.TryGetProperty("estado_consistencia", out var e) && e.GetString() == "observado") return true;
        }
        catch { }
        return false;
    }

    public async Task<int?> GetPersonaIdByDniAsync(string dni)
    {
        var p = await BuscarPersonaPorDocumentoAsync(dni);
        if (p is null) return null;
        return GetInt(p.Value, "id");
    }

    public async Task ObservarPersonaAsync(int personaId, string motivo="")
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(motivo), "motivo");
        var resp = await _http.PostAsync($"{_baseUrl}/v2/persons/{personaId}/observar", form);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new Exception(body);
    }

    public async Task<int> SyncProcesosFromRemoteAsync()
    {
        var remote = await GetProcesosAsync(sincronizar: false);
        return await SyncProcesosConV2Async(remote);
    }

    private async Task<int> SyncProcesosConV2Async(string remoteBody)
    {
        using var doc = JsonDocument.Parse(remoteBody);
        var arr = doc.RootElement.TryGetProperty("res", out var r) ? r
            : doc.RootElement.TryGetProperty("datos", out var d) ? d : default;
        if (arr.ValueKind != JsonValueKind.Array)
            throw new Exception("Admisi?n devolvi? una lista de procesos inv?lida.");
        int sincronizados = 0;
        foreach (var item in arr.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var idEl) ? idEl
                : item.TryGetProperty("value", out var value) ? value : default;
            string codigo = id.ValueKind == JsonValueKind.String ? id.GetString() ?? ""
                : id.ValueKind == JsonValueKind.Number ? id.GetRawText() : "";
            var label = item.TryGetProperty("nombre", out var nombreEl) ? nombreEl
                : item.TryGetProperty("label", out var l) ? l : default;
            string nombre = label.ValueKind == JsonValueKind.String ? label.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(codigo) || string.IsNullOrWhiteSpace(nombre))
                throw new Exception($"Proceso de Admisi?n inv?lido. Se sincronizaron {sincronizados} antes del error.");
            try
            {
                var result = await CreateProcesoV2Async(codigo, nombre);
                using var local = JsonDocument.Parse(result);
                if (GetStr(local.RootElement, "nombre") != nombre)
                    await UpdateProcesoV2Async(GetInt(local.RootElement, "id"), nombre: nombre);
                sincronizados++;
            }
            catch (Exception ex)
            {
                throw new Exception($"No se pudo sincronizar el proceso {codigo}. Se completaron {sincronizados}: {ex.Message}", ex);
            }
        }
        return sincronizados;
    }

    // ===== Registros =====

    public async Task<byte[]?> GetHuellaImagenAsync(int registroId)
    {
        try
        {
            var resp = await _http.GetAsync($"{_baseUrl}/v2/huellas/{registroId}/imagen");
            if (!resp.IsSuccessStatusCode)
                return null;
            return await resp.Content.ReadAsByteArrayAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GetHuellaImagen: {ex.Message}");
            return null;
        }
    }

    public async Task<string> GetHuellasObservadasAsync(int limit = 50, int offset = 0)
    {
        return await GetStringAsync($"{_baseUrl}/v2/huellas?estado_consistencia=observado&limit={limit}&offset={offset}&proceso_id={ActiveProcess.Required.Id}");
    }
    public async Task<string> GetHuellasAsync(int limit = 50, int offset = 0)
    {
        return await GetStringAsync($"{_baseUrl}/v2/huellas?limit={limit}&offset={offset}&proceso_id={ActiveProcess.Required.Id}");
    }

    public async Task<string> ResolverHuellaObservadaAsync(int huellaId, string accion)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(accion), "accion");
        return await PostFormAsync($"{_baseUrl}/v2/huellas/{huellaId}/resolver", form);
    }

    public async Task DeleteHuellaAsync(int huellaId)
    {
        var resp = await _http.DeleteAsync($"{_baseUrl}/v2/huellas/{huellaId}");
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new Exception(body);
    }

    public async Task<string> GetSyncAsync(string? since, int limit = 500)
    {
        var url = $"{_baseUrl}/v2/sync?limit={limit}";
        if (!string.IsNullOrWhiteSpace(since)) url += $"&since={Uri.EscapeDataString(since)}";
        return await GetStringAsync(url);
    }

    public async Task<string> GetAuditoriaAsync(string accion="", int limit=50, int offset=0)
    {
        var url = $"{_baseUrl}/v2/auditoria?limit={limit}&offset={offset}";
        if (!string.IsNullOrWhiteSpace(accion)) url += $"&accion={Uri.EscapeDataString(accion)}";
        return await GetStringAsync(url);
    }

    public async Task<string> GetRegistrosAsync(string dni, CancellationToken cancellation = default, bool incluirNombresProcesos = true, string? importToken = null)
    {
        var persona = await BuscarPersonaPorDocumentoAsync(dni, cancellation, importToken);
        var registros = new List<object>();

        if (persona is not null)
        {
            var detalleJson = await GetStringAsync($"{_baseUrl}/v2/persons/{GetInt(persona.Value, "id")}", cancellation, importToken);
            var detalle = JsonDocument.Parse(detalleJson).RootElement;

            foreach (var h in detalle.GetProperty("huellas").EnumerateArray())
            {
                registros.Add(new Dictionary<string, object?>
                {
                    ["id"] = GetInt(h, "id"),
                    ["dni"] = dni,
                    ["id_proceso"] = GetIntOrNull(h, "proceso_id") ?? 0,
                    ["etapa"] = GetStr(h, "etapa"),
                    ["mano"] = GetStr(h, "mano"),
                    ["dedo"] = GetStr(h, "dedo"),
                    ["estado_consistencia"] = GetStr(h, "estado_consistencia"),
                    ["tiene_huella"] = true,
                    ["nombres"] = GetStr(detalle, "nombres"),
                    ["apellidos"] = GetStr(detalle, "apellidos"),
                    ["fecha_registro"] = GetStr(h, "fecha_creacion"),
                });
            }
        }

        if (incluirNombresProcesos) try
        {
            var mapa = await GetNombresProcesosMapAsync();
            foreach (Dictionary<string, object?> r in registros.Cast<Dictionary<string, object?>>())
            {
                int pid = r["id_proceso"] is int v ? v : 0;
                r["proceso_nombre"] = mapa.TryGetValue(pid, out var n) && !string.IsNullOrWhiteSpace(n) ? n : (pid == 0 ? "—" : $"Proceso {pid}");
            }
        } catch { }

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["total"] = registros.Count,
            ["data"] = registros,
        });
    }

    public async Task<string> SaveRegistroAsync(string dni, int idProceso, string etapa, byte[]? huella, string mano = "derecha", string dedo = "indice", int dpi = 500, bool bloquearInconsistentes = true, bool observarInconsistentes = true)
    {
        if (huella == null)
            throw new Exception("No hay huella para registrar");
        if (string.IsNullOrWhiteSpace(mano) || string.IsNullOrWhiteSpace(dedo))
            throw new Exception("Mano y dedo son obligatorios");

        int? procesoId;
        try { procesoId = await ResolverProcesoV2Async(idProceso); }
        catch (Exception ex)
        {
            throw new Exception($"No se pudo asociar la huella al proceso seleccionado ({idProceso}). No se guardó la huella.", ex);
        }
        // El panel de examen consulta las huellas de la inscripción actual. Guardarla
        // solo en el padrón global haría que el registro pareciera exitoso, pero no
        // aparecería al buscar al postulante en ese proceso.
        if (!procesoId.HasValue)
            throw new Exception($"No se pudo asociar la huella al proceso seleccionado ({idProceso}). No se guardó la huella.");

        var etapaLimpia = etapa.EndsWith(" (Izq)", StringComparison.OrdinalIgnoreCase) ? etapa[..^" (Izq)".Length] : etapa;
        mano = mano.ToLowerInvariant();
        dedo = dedo.ToLowerInvariant();

        var json = await EnrollV2Async(dni, mano, huella, procesoId, etapaLimpia, dedo, bloquearInconsistentes, observarInconsistentes);

        var huellaId = 0;
        string estadoConsistencia = "";
        string estadoInscripcion = GetStr(json, "estado");
        var huellas = json.TryGetProperty("huellas", out var hArr) && hArr.ValueKind == JsonValueKind.Array ? hArr : default;
        if (huellas.ValueKind == JsonValueKind.Array && huellas.GetArrayLength() > 0)
        {
            huellaId = GetInt(huellas[0], "huella_id");
            estadoConsistencia = GetStr(huellas[0], "estado_consistencia");
            if (string.IsNullOrWhiteSpace(estadoConsistencia))
                estadoConsistencia = GetStr(huellas[0], "estado");
        }
        if (string.IsNullOrWhiteSpace(estadoConsistencia))
            estadoConsistencia = estadoInscripcion;

        var msg = $"Huella registrada (estado inscripción: {estadoInscripcion})";
        if (!string.IsNullOrWhiteSpace(estadoConsistencia) && !estadoInscripcion.Contains(estadoConsistencia, StringComparison.OrdinalIgnoreCase))
            msg += $" — {estadoConsistencia}";

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = huellaId,
            ["dni"] = dni,
            ["id_proceso"] = idProceso,
            ["etapa"] = etapa,
            ["tiene_huella"] = true,
            ["estado"] = estadoInscripcion,
            ["estado_consistencia"] = estadoConsistencia,
            ["message"] = msg,
        });
    }

    public async Task<string> CompareByDniAsync(string dni, byte[] huella, int dpi = 500)
    {
        var persona = await BuscarPersonaPorDocumentoAsync(dni);

        if (persona is null)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["matched"] = false,
                ["message"] = "No hay registros biométricos para este DNI",
                ["total"] = 0,
                ["comparaciones"] = new List<object>(),
            });
        }

        var personaId = GetInt(persona.Value, "id");

        using var form = new MultipartFormDataContent();
        form.Add(CreateFileContent(huella, "image/png"), "huella", "huella.png");
        var body = await PostFormAsync($"{_baseUrl}/v2/persons/{personaId}/compare-huellas", form);
        var json = JsonDocument.Parse(body).RootElement;

        var matched = json.GetProperty("matched").GetBoolean();
        var score = json.GetProperty("score").GetDouble();
        var total = json.GetProperty("total").GetInt32();

        var comparaciones = new List<object>();
        Dictionary<string, object?>? mejor = null;

        Dictionary<int, string> mapaNombres = new();
        try { mapaNombres = await GetNombresProcesosMapAsync(); } catch { }
        foreach (var c in json.GetProperty("comparaciones").EnumerateArray())
        {
            int pidC = GetIntOrNull(c, "proceso_id") ?? 0;
            var item = new Dictionary<string, object?>
            {
                ["id"] = GetInt(c, "huella_id"),
                ["origen"] = "Histórico",
                ["dni"] = dni,
                ["id_proceso"] = pidC,
                ["proceso_nombre"] = mapaNombres.TryGetValue(pidC, out var nn) && !string.IsNullOrWhiteSpace(nn) ? nn : (pidC == 0 ? "—" : $"Proceso {pidC}"),
                ["etapa"] = GetStr(c, "etapa"),
                ["mano"] = GetStr(c, "mano"),
                ["dedo"] = GetStr(c, "dedo"),
                ["fecha_registro"] = GetStr(c, "fecha_creacion"),
                ["score"] = c.GetProperty("score").GetDouble(),
                ["coincide"] = c.GetProperty("coincide").GetBoolean(),
            };
            comparaciones.Add(item);

            if (item["coincide"] is true &&
                (mejor is null || (double)item["score"]! > (double)mejor["score"]!))
                mejor = item;
        }

        var result = new Dictionary<string, object?>
        {
            ["matched"] = matched,
            ["score"] = score,
            ["total"] = total,
            ["comparaciones"] = comparaciones,
        };

        if (matched && mejor is not null)
        {
            result["registro"] = new Dictionary<string, object?>
            {
                ["id"] = mejor["id"],
                ["dni"] = dni,
                ["id_proceso"] = mejor["id_proceso"],
                ["proceso_nombre"] = mejor["proceso_nombre"],
                ["etapa"] = mejor["etapa"],
                ["mano"] = mejor["mano"],
                ["dedo"] = mejor["dedo"],
                ["fecha_registro"] = mejor["fecha_registro"],
                ["origen"] = "Histórico",
            };
        }
        else if (total > 0)
        {
            result["message"] = "No se encontró coincidencia para este DNI";
        }
        else
        {
            result["message"] = "No hay registros biométricos para este DNI";
        }

        return JsonSerializer.Serialize(result);
    }

    public async Task<string> CompareGlobalAsync(byte[] huella, int dpi = 500, double threshold = 40.0, string? mano = null, bool incluirObservadas = false)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(threshold.ToString(CultureInfo.InvariantCulture)), "threshold");
        if (!string.IsNullOrEmpty(mano))
            form.Add(new StringContent(mano), "mano");
        form.Add(new StringContent(incluirObservadas ? "true" : "false"), "incluir_observadas");
        form.Add(CreateFileContent(huella, "image/png"), "huella", "huella.png");

        var body = await PostFormAsync($"{_baseUrl}/v2/identify-with-history", form);
        var json = JsonDocument.Parse(body).RootElement;

        var coincidencias = new List<object>();
        foreach (var c in json.GetProperty("coincidencias").EnumerateArray())
        {
            coincidencias.Add(new Dictionary<string, object?>
            {
                ["id"] = GetInt(c, "huella_id"),
                ["persona_id"] = GetInt(c, "persona_id"),
                ["origen"] = "Histórico",
                ["dni"] = GetStr(c, "documento"),
                ["id_proceso"] = GetIntOrNull(c, "proceso_id") ?? 0,
                ["etapa"] = GetStr(c, "etapa"),
                ["mano"] = GetStr(c, "mano"),
                ["dedo"] = GetStr(c, "dedo"),
                ["fecha_registro"] = GetStr(c, "fecha_creacion"),
                ["score"] = c.GetProperty("score").GetDouble(),
            });
        }

        var matched = json.GetProperty("matched").GetBoolean();
        var result = new Dictionary<string, object?>
        {
            ["matched"] = matched,
            ["total"] = coincidencias.Count,
            ["coincidencias"] = coincidencias,
        };

        if (matched && coincidencias.Count > 0)
        {
            // v2 devuelve las coincidencias ordenadas por score descendente
            var mejor = (Dictionary<string, object?>)coincidencias[0];
            result["score"] = mejor["score"];
            result["registro"] = new Dictionary<string, object?>
            {
                ["id"] = mejor["id"],
                ["persona_id"] = mejor["persona_id"],
                ["dni"] = mejor["dni"],
                ["id_proceso"] = mejor["id_proceso"],
                ["etapa"] = mejor["etapa"],
                ["mano"] = mejor["mano"],
                ["dedo"] = mejor["dedo"],
                ["fecha_registro"] = mejor["fecha_registro"],
                ["origen"] = "Histórico",
            };
            result["message"] = $"Se encontraron {coincidencias.Count} coincidencia(s)";
        }
        else
        {
            result["score"] = 0;
            result["message"] = "No se encontró coincidencia";
        }

        // Enriquecer con nombre de proceso para mostrar en UI (no solo id)
        try
        {
            var mapa = await GetNombresProcesosMapAsync();
            foreach (Dictionary<string, object?> it in coincidencias.Cast<Dictionary<string, object?>>())
            {
                int pid = it["id_proceso"] is int v ? v : 0;
                it["proceso_nombre"] = mapa.TryGetValue(pid, out var n) && !string.IsNullOrWhiteSpace(n) ? n : (pid == 0 ? "—" : $"Proceso {pid}");
            }
            if (result.TryGetValue("registro", out var regObj) && regObj is Dictionary<string, object?> reg)
            {
                int pid = reg["id_proceso"] is int v2 ? v2 : 0;
                reg["proceso_nombre"] = mapa.TryGetValue(pid, out var n2) && !string.IsNullOrWhiteSpace(n2) ? n2 : (pid == 0 ? "—" : $"Proceso {pid}");
            }
        } catch { }

        return JsonSerializer.Serialize(result);
    }

    public async Task<string> GetNombreProcesoAsync(int id)
    {
        var mapa = await GetNombresProcesosMapAsync();
        return mapa.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n) ? n : (id == 0 ? "—" : $"Proceso {id}");
    }

    private async Task<Dictionary<int, string>> GetNombresProcesosMapAsync()
    {
        try
        {
            var body = await GetStringAsync($"{_baseUrl}/v2/processes");
            var arr = JsonDocument.Parse(body).RootElement;
            if (arr.ValueKind == JsonValueKind.Array)
            {
                lock (_nombresProcesos)
                {
                    foreach (var p in arr.EnumerateArray())
                    {
                        int pid = p.TryGetProperty("id", out var ide) && ide.ValueKind == JsonValueKind.Number ? ide.GetInt32() : 0;
                        if (pid == 0) continue;
                        string codigo = p.TryGetProperty("codigo", out var c) ? c.GetString() ?? "" : "";
                        string nombre = p.TryGetProperty("nombre", out var n) ? n.GetString() ?? "" : "";
                        string label = !string.IsNullOrWhiteSpace(nombre) ? nombre : codigo;
                        if (!string.IsNullOrWhiteSpace(label)) _nombresProcesos[pid] = label;
                    }
                }
            }
        } catch { }
        lock (_nombresProcesos) return new Dictionary<int, string>(_nombresProcesos);
    }

    public async Task<string> GetPersonaDetalleAsync(int personaId)
    {
        return await GetStringAsync($"{_baseUrl}/v2/persons/{personaId}");
    }

    public async Task<string> UpdatePersonaAsync(int personaId, string? nombres, string? apellidos, string? metadatosJson)
    {
        var dict = new Dictionary<string, object?>();
        if (nombres != null) dict["nombres"] = nombres;
        if (apellidos != null) dict["apellidos"] = apellidos;
        if (metadatosJson != null)
        {
            try { dict["metadatos"] = JsonDocument.Parse(metadatosJson).RootElement; }
            catch (Exception ex) { throw new Exception("JSON inválido: " + ex.Message); }
        }
        using var content = new StringContent(JsonSerializer.Serialize(dict), System.Text.Encoding.UTF8, "application/json");
        var resp = await _http.PutAsync($"{_baseUrl}/v2/persons/{personaId}", content);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new Exception(body);
        return body;
    }

    // ===== Helpers v2 =====

    /// <summary>POST /v2/enroll — registra una huella en el padrón (sin proceso) o en un proceso.</summary>
    private async Task<JsonElement> EnrollV2Async(
        string? documento, string mano, byte[] huella,
        int? procesoId = null, string? etapa = null, string dedo = "indice", bool bloquear = true, bool observar = true,
        string nombres = "", string apellidos = "", CancellationToken cancellation = default, string? importToken = null)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(documento ?? ""), "documento");
        form.Add(new StringContent(mano), "mano");
        form.Add(new StringContent(dedo), "dedo");
        form.Add(new StringContent(nombres ?? ""), "nombres");
        form.Add(new StringContent(apellidos ?? ""), "apellidos");
        form.Add(new StringContent(bloquear ? "true" : "false"), "bloquear");
        form.Add(new StringContent(observar ? "true" : "false"), "observar");
        if (procesoId is not null)
            form.Add(new StringContent(procesoId.Value.ToString(CultureInfo.InvariantCulture)), "proceso_id");
        if (!string.IsNullOrEmpty(etapa))
            form.Add(new StringContent(etapa), "etapa");
        form.Add(CreateFileContent(huella, "image/png"), "huella", "huella.png");

        var body = await PostFormAsync($"{_baseUrl}/v2/enroll", form, cancellation, importToken);
        return JsonDocument.Parse(body).RootElement;
    }

    /// <summary>Valida consistencia sin guardar (POST /v2/validate-fingerprint). Si la persona no existe, se considera consistente.</summary>
    public async Task<(bool consistente, double puntaje, string mensaje)> ValidateFingerprintAsync(string dni, string mano, string dedo, byte[] huella)
    {
        var persona = await BuscarPersonaPorDocumentoAsync(dni);
        if (persona is null) return (true, 0, "Sin referencia previa — primera captura");
        var personaId = GetInt(persona.Value, "id");
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(personaId.ToString(CultureInfo.InvariantCulture)), "persona_id");
        form.Add(new StringContent(mano), "mano");
        form.Add(new StringContent(dedo), "dedo");
        form.Add(CreateFileContent(huella, "image/png"), "huella", "huella.png");
        var body = await PostFormAsync($"{_baseUrl}/v2/validate-fingerprint", form);
        var json = JsonDocument.Parse(body).RootElement;
        return (
            json.GetProperty("consistente").GetBoolean(),
            json.TryGetProperty("puntaje", out var p) ? p.GetDouble() : 0,
            json.TryGetProperty("mensaje", out var m) ? m.GetString() ?? "" : ""
        );
    }

    /// <summary>Busca la persona con documento exacto (GET /v2/persons?documento=).</summary>
    private async Task<JsonElement?> BuscarPersonaPorDocumentoAsync(string dni, CancellationToken cancellation = default, string? importToken = null)
    {
        var body = await GetStringAsync($"{_baseUrl}/v2/persons?documento={Uri.EscapeDataString(dni)}", cancellation, importToken);
        var json = JsonDocument.Parse(body).RootElement;

        foreach (var p in json.GetProperty("data").EnumerateArray())
        {
            if (GetStr(p, "documento") == dni)
                return p.Clone();
        }
        return null;
    }

    /// <summary>Comprueba que el ID canónico de get-procesos esté sincronizado en v2.
    /// La API conserva ese mismo ID y traduce al registro interno en el servidor.</summary>
    private async Task<int?> ResolverProcesoV2Async(int idProceso)
    {
        try
        {
            var procesosV2 = JsonDocument.Parse(
                await GetStringAsync($"{_baseUrl}/v2/processes")).RootElement;

            // 1) Código exacto
            foreach (var p in procesosV2.EnumerateArray())
            {
                if (GetStr(p, "codigo") == idProceso.ToString(CultureInfo.InvariantCulture))
                {
                    // /v2/enroll espera el ID externo canónico (el de get-procesos),
                    // no el ID interno de la fila de procesos en la base de datos.
                    return idProceso;
                }
            }

            // Crear solo con el mismo ID exacto de get-procesos; no emparejar por nombre.
            var etiqueta = await ObtenerEtiquetaProcesoLaravelAsync(idProceso);
            if (etiqueta is not null)
            {
                // POST /v2/processes usa X-API-Key, no X-Admin-Key.
                try
                {
                    var payload = JsonSerializer.Serialize(new { codigo = idProceso.ToString(CultureInfo.InvariantCulture), nombre = etiqueta, estado = "activo" });
                    using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
                    var resp = await _http.PostAsync($"{_baseUrl}/v2/processes", content);
                    var body = await resp.Content.ReadAsStringAsync();
                    if (resp.IsSuccessStatusCode)
                    {
                        // El proceso ya se creó con el código canónico exacto.
                        // Mantener ese ID para las cargas a /v2/enroll.
                        return idProceso;
                    }
                }
                catch { }
            }
        }
        catch { }
        // Proceso opcional: no bloquear el guardado, se registra solo en padrón
        System.Diagnostics.Debug.WriteLine($"ResolverProcesoV2: proceso {idProceso} no resuelto, se guardará sin proceso");
        return null;
    }

    /// <summary>Obtiene (y cachea) la etiqueta de un proceso desde la API de Admisión (soporta /get-procesos y /get-select-procesos).</summary>
    private async Task<string?> ObtenerEtiquetaProcesoLaravelAsync(int idProceso)
    {
        try
        {
            var body = await GetProcesosAsync();
            var json = JsonDocument.Parse(body).RootElement;
            // Formato /api/get-procesos: {res:[{id,nombre}]}
            if (json.TryGetProperty("res", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in resArr.EnumerateArray())
                    if (item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.GetInt32() == idProceso
                        && item.TryGetProperty("nombre", out var nEl))
                        return nEl.GetString();
            }
            // Formato /api/get-select-procesos: {datos:[{value,label}]}
            if (json.TryGetProperty("datos", out var datosArr) && datosArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in datosArr.EnumerateArray())
                    if (item.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt32() == idProceso
                        && item.TryGetProperty("label", out var l))
                        return l.GetString();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"ObtenerEtiquetaProcesoLaravel: {ex.Message}");
        }
        return null;
    }

    /// <summary>Normaliza un texto para comparación: mayúsculas, sin acentos ni separadores.</summary>
    private static string Normalizar(string texto)
    {
        var formaD = texto.Trim().ToUpperInvariant().Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder();
        foreach (var ch in formaD)
        {
            var cat = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            if (!char.IsLetterOrDigit(ch)) continue;
            sb.Append(ch);
        }
        return sb.ToString().Normalize(System.Text.NormalizationForm.FormC);
    }

    private async Task<string> PostFormAsync(string url, MultipartFormDataContent form, CancellationToken cancellation = default, string? importToken = null)
    {
        using var resp = await RateLimitedRequest.SendAsync(_http, HttpMethod.Post, url, form, cancellation, importToken);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new Exception(ExtraerError(body, (int)resp.StatusCode));
        return body;
    }

    private async Task<string> GetStringAsync(string url, CancellationToken cancellation = default, string? importToken = null)
    {
        using var resp = await RateLimitedRequest.SendAsync(_http, HttpMethod.Get, url, cancellation: cancellation, importToken: importToken);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new Exception(ExtraerError(body, (int)resp.StatusCode));
        return body;
    }

    private static string ExtraerError(string body, int status, bool incluirCodigo = true)
    {
        string prefijo = incluirCodigo ? $"HTTP {status}: " : "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                return prefijo + err.GetString();
            if (doc.RootElement.TryGetProperty("detail", out var det) &&
                (incluirCodigo || det.ValueKind == JsonValueKind.String))
                return prefijo + det;
        }
        catch { }
        return incluirCodigo ? prefijo + body : "No se pudo completar la operación.";
    }

    private static string GetStr(JsonElement e, string prop, string def = "")
        => e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? def : def;

    private static int GetInt(JsonElement e, string prop, int def = 0)
        => e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : def;

    private static int? GetIntOrNull(JsonElement e, string prop)
        => e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static StreamContent CreateFileContent(byte[] data, string contentType)
    {
        var content = new StreamContent(new MemoryStream(data));
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return content;
    }

    public void Dispose()
    {
        _http.Dispose();
        _photoPrivateKey?.Dispose();
    }
}
