using System.Net.Http;
using System.IO;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AdmisionBiometrica;

public partial class BackendService
{
    private static readonly HttpClient _examHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly SemaphoreSlim _examSessionLock = new(1, 1);
    private async Task<HttpResponseMessage> SendExamLoginAsync(MultipartFormDataContent form)
    {
        try
        {
            var response = await _http.PostAsync($"{_baseUrl}/v2/exam/login", form);
            if (_apiKey.Length == 0 || ((int)response.StatusCode < 500 && response.StatusCode != System.Net.HttpStatusCode.NotFound))
                return response;
            App.ExamSessionError = ExtraerError(await response.Content.ReadAsStringAsync(), (int)response.StatusCode);
            response.Dispose();
        }
        catch (HttpRequestException ex) when (_apiKey.Length > 0) { App.ExamSessionError = "No se pudo contactar al servidor de examen: " + ex.Message; }
        catch (TaskCanceledException) when (_apiKey.Length > 0) { App.ExamSessionError = "El servidor de examen no respondió a tiempo."; }
        // Conserva el login real de Admisión si el servidor local no está disponible.
        // Este camino no emite sesión ni permisos para las rutas de examen.
        return await _httpAdmision.PostAsync($"{ADMISION_URL}/api/login", form);
    }

    public async Task EnsureExamSessionAsync(bool force = false)
    {
        if (!force && App.HasExamSession) return;
        await _examSessionLock.WaitAsync();
        try
        {
            if (!force && App.HasExamSession) return;
            if (string.IsNullOrWhiteSpace(App.AuthToken)) throw new Exception("Inicie sesión en Admisión nuevamente.");
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/v2/exam/session");
            AddDesktopKey(request.Headers);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", App.AuthToken);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var response = await _examHttp.SendAsync(request, timeout.Token);
            var text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode) throw new Exception(ExtraerError(text, (int)response.StatusCode));
            using var doc = JsonDocument.Parse(text);
            App.ExamToken = doc.RootElement.GetProperty("exam_token").GetString() ?? "";
            if (App.ExamToken.Length == 0) throw new Exception("Admisión no emitió una sesión válida. Inicie sesión nuevamente.");
            App.ExamSessionError = "";
        }
        catch (Exception ex) { App.ExamSessionError = ex.Message; throw; }
        finally { _examSessionLock.Release(); }
    }

    private async Task<byte[]> ExamRequestAsync(string path, HttpMethod method, HttpContent? content = null,
        CancellationToken cancellation = default, TimeSpan? timeoutDuration = null)
    {
        await EnsureExamSessionAsync();
        var bytes = content == null ? null : await content.ReadAsByteArrayAsync(cancellation);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(timeoutDuration ?? TimeSpan.FromMinutes(5));
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(method, $"{_baseUrl}/v2/exam/{path}");
            if (bytes != null)
            {
                request.Content = new ByteArrayContent(bytes);
                foreach (var header in content!.Headers) request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", App.ExamToken);
            AddDesktopKey(request.Headers);
            using var response = await _examHttp.SendAsync(request, timeout.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && attempt == 0)
            {
                App.ExamToken = "";
                await EnsureExamSessionAsync();
                continue;
            }
            if (!response.IsSuccessStatusCode)
                throw new Exception(ExtraerError(await response.Content.ReadAsStringAsync(),
                    (int)response.StatusCode, incluirCodigo: false));
            return await response.Content.ReadAsByteArrayAsync(timeout.Token);
        }
        throw new Exception("No se pudo revalidar la sesión de examen.");
    }

    public async Task<JsonElement> ExamGetAsync(string path, CancellationToken cancellation = default)
    {
        using var doc = JsonDocument.Parse(await ExamRequestAsync(path, HttpMethod.Get, cancellation: cancellation));
        return doc.RootElement.Clone();
    }

    public async Task<JsonElement> ExamPostAsync(string path, object payload)
    {
        using var doc = JsonDocument.Parse(await ExamRequestAsync(path, HttpMethod.Post,
            new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")));
        return doc.RootElement.Clone();
    }

    public async Task<JsonElement> ExamScanAsync(int processId, byte[] image, string hand, string finger, string? dni, CancellationToken cancellation = default)
    {
        using var form = new MultipartFormDataContent();
        // Compatibilidad con servidores anteriores que exigen estos campos.
        // Sin DNI, la búsqueda 1:N ignora estos valores e identifica mano/dedo entre todas las referencias.
        form.Add(new StringContent(string.IsNullOrWhiteSpace(hand) ? "derecha" : hand), "mano");
        form.Add(new StringContent(string.IsNullOrWhiteSpace(finger) ? "indice" : finger), "dedo");
        if (!string.IsNullOrWhiteSpace(dni)) form.Add(new StringContent(dni), "dni");
        form.Add(CreateFileContent(image, "image/png"), "huella", "captura.png");
        using var doc = JsonDocument.Parse(await ExamRequestAsync($"{processId}/biometric", HttpMethod.Post, form, cancellation));
        return doc.RootElement.Clone();
    }

    public async Task<JsonElement> ExamPreviewAsync(int processId, string path)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(path)), "archivo", Path.GetFileName(path));
        using var doc = JsonDocument.Parse(await ExamRequestAsync($"{processId}/distribution/preview", HttpMethod.Post, form));
        return doc.RootElement.Clone();
    }

    public Task<byte[]> ExamTemplateAsync() => ExamRequestAsync("template", HttpMethod.Get);

    public async Task<(byte[] Bytes, int PhotosRecovered, string? PhotoError)> ExamMediaArchiveAsync(int processId)
    {
        var archiveBytes = await ExamRequestAsync($"{processId}/media-export", HttpMethod.Get,
            timeoutDuration: TimeSpan.FromMinutes(30));
        int photosRecovered = 0;
        string? photoError = null;
        if (!App.PhotoPublicKeyRegistered)
        {
            photoError = "El servicio de fotos no tiene registrada la clave pública RSA de esta sesión. Cierre sesión e inicie nuevamente.";
        }
        else
        {
            try
            {
                var index = await ExamGetAsync($"{processId}/media-export/dnis");
                using var memory = new MemoryStream(archiveBytes.Length);
                memory.Write(archiveBytes);
                memory.Position = 0;
                using (var archive = new ZipArchive(memory, ZipArchiveMode.Update))
                {
                    foreach (var item in index.GetProperty("data").EnumerateArray())
                    {
                        var dni = item.GetString();
                        if (string.IsNullOrWhiteSpace(dni)) continue;
                        try
                        {
                            var photo = await GetFotoAsync(dni, processId);
                            if (photo is not { Length: > 3 } || photo[0] != 0xff || photo[1] != 0xd8 || photo[2] != 0xff)
                                continue;
                            archive.GetEntry($"fotos/{dni}.jpg")?.Delete();
                            var entry = archive.CreateEntry($"fotos/{dni}.jpg", CompressionLevel.Optimal);
                            await using var output = entry.Open();
                            await output.WriteAsync(photo);
                            photosRecovered++;
                        }
                        catch (Exception ex)
                        {
                            photoError ??= ex.Message;
                        }
                    }
                }
                archiveBytes = memory.ToArray();
            }
            catch (Exception ex)
            {
                photoError ??= ex.Message;
            }
        }
        return (archiveBytes, photosRecovered, photoError);
    }
}
