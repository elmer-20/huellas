using System.Net.Http;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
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
            {
                var detail = ExtraerError(await response.Content.ReadAsStringAsync(),
                    (int)response.StatusCode, incluirCodigo: false);
                throw new Exception($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}: {detail}");
            }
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

    public async Task<(int PhotosRecovered, string? PhotoError)> ExamMediaArchiveAsync(
        int processId, string destinationPath, Action<string>? reportStatus = null,
        CancellationToken cancellationToken = default)
    {
        var unique = Guid.NewGuid().ToString("N");
        var sourcePath = destinationPath + "." + unique + ".source.tmp";
        var outputPath = destinationPath + "." + unique + ".ready.tmp";
        int photosRecovered = 0;
        string? photoError = null;
        try
        {
            reportStatus?.Invoke("El servidor está preparando el ZIP de fotos y huellas...");
            await DownloadExamMediaToFileAsync(processId, sourcePath, cancellationToken);
            var documentsResponse = await ExamGetAsync($"{processId}/media-export/dnis", cancellationToken);
            var documents = new List<string>();
            var seenDocuments = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in documentsResponse.GetProperty("data").EnumerateArray())
            {
                var dni = item.GetString();
                if (dni is { Length: 8 } && IsDni(dni) && seenDocuments.Add(dni)) documents.Add(dni);
            }

            if (!App.PhotoPublicKeyRegistered)
                photoError = "El servicio de fotos no tiene registrada la clave pública RSA de esta sesión. Cierre sesión e inicie nuevamente.";

            using (var sourceArchive = ZipFile.OpenRead(sourcePath))
            using (var outputArchive = ZipFile.Open(outputPath, ZipArchiveMode.Create))
            {
                var documentSet = new HashSet<string>(documents, StringComparer.Ordinal);
                var sourcePhotos = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
                foreach (var sourceEntry in sourceArchive.Entries)
                {
                    const string photoFolder = "fotos/";
                    var name = sourceEntry.FullName;
                    if (name.StartsWith(photoFolder, StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
                    {
                        var dni = name.Substring(photoFolder.Length, name.Length - photoFolder.Length - 4);
                        if (documentSet.Contains(dni))
                        {
                            sourcePhotos.TryAdd(dni, sourceEntry);
                            if (App.PhotoPublicKeyRegistered) continue;
                        }
                    }

                    await CopyZipEntryAsync(sourceEntry, outputArchive, cancellationToken);
                }

                if (App.PhotoPublicKeyRegistered)
                {
                    const int photoConcurrency = 8;
                    for (int offset = 0; offset < documents.Count; offset += photoConcurrency)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var count = Math.Min(photoConcurrency, documents.Count - offset);
                        var tasks = new Task<(string Dni, byte[]? Photo, string? Error)>[count];
                        for (int i = 0; i < count; i++)
                        {
                            var dni = documents[offset + i];
                            tasks[i] = DownloadPhotoAsync(dni);
                        }
                        var results = await Task.WhenAll(tasks);
                        foreach (var result in results)
                        {
                            if (result.Error is not null) photoError ??= result.Error;
                            var photo = result.Photo;
                            if (photo is { Length: > 3 } && photo[0] == 0xff && photo[1] == 0xd8 && photo[2] == 0xff)
                            {
                                var entry = outputArchive.CreateEntry($"fotos/{result.Dni}.jpg", CompressionLevel.NoCompression);
                                await using var output = entry.Open();
                                await output.WriteAsync(photo, cancellationToken);
                                photosRecovered++;
                            }
                            else if (sourcePhotos.TryGetValue(result.Dni, out var fallback))
                            {
                                await CopyZipEntryAsync(fallback, outputArchive, cancellationToken);
                            }
                        }
                        if ((offset + count) % 80 == 0 || offset + count == documents.Count)
                            reportStatus?.Invoke($"Recuperando fotos: {Math.Min(offset + count, documents.Count)}/{documents.Count}");
                    }
                }
            }

            File.Move(outputPath, destinationPath, overwrite: true);
            return (photosRecovered, photoError);
        }
        finally
        {
            if (File.Exists(sourcePath)) File.Delete(sourcePath);
            if (File.Exists(outputPath)) File.Delete(outputPath);
        }

        async Task<(string Dni, byte[]? Photo, string? Error)> DownloadPhotoAsync(string dni)
        {
            try { return (dni, await GetFotoAsync(dni, processId), null); }
            catch (Exception ex) { return (dni, null, ex.Message); }
        }

        static bool IsDni(string value)
        {
            foreach (var character in value)
                if (character is < '0' or > '9') return false;
            return true;
        }

        static async Task CopyZipEntryAsync(ZipArchiveEntry source, ZipArchive target, CancellationToken cancellation)
        {
            var entry = target.CreateEntry(source.FullName, CompressionLevel.NoCompression);
            if (source.FullName.EndsWith("/", StringComparison.Ordinal)) return;
            await using var input = source.Open();
            await using var output = entry.Open();
            await input.CopyToAsync(output, 128 * 1024, cancellation);
        }
    }

    private async Task DownloadExamMediaToFileAsync(int processId, string path, CancellationToken cancellationToken)
    {
        await EnsureExamSessionAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromHours(2));
        var started = await ExamPostAsync($"{processId}/media-export/jobs", new { });
        var jobId = started.GetProperty("job_id").GetString()
            ?? throw new Exception("El servidor no devolvió el identificador de preparación del ZIP.");
        string statusPath = $"media-export/jobs/{jobId}";
        string downloadPath = $"media-export/jobs/{jobId}/download";
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromSeconds(3), timeout.Token);
            var status = await ExamGetAsync(statusPath, timeout.Token);
            var state = status.GetProperty("status").GetString();
            if (state == "error")
                throw new Exception(status.TryGetProperty("error", out var error) ? error.GetString() : "No se pudo preparar el ZIP.");
            if (state == "ready") break;
        }
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/v2/exam/{downloadPath}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", App.ExamToken);
            AddDesktopKey(request.Headers);
            using var response = await _examHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && attempt == 0)
            {
                App.ExamToken = "";
                await EnsureExamSessionAsync(force: true);
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                var detail = ExtraerError(await response.Content.ReadAsStringAsync(timeout.Token),
                    (int)response.StatusCode, incluirCodigo: false);
                throw new Exception($"HTTP {(int)response.StatusCode} {response.ReasonPhrase} al descargar el ZIP: {detail}");
            }

            await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
            await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await source.CopyToAsync(file, 128 * 1024, timeout.Token);
            return;
        }
        throw new Exception("No se pudo revalidar la sesión de examen para descargar el ZIP.");
    }
}
