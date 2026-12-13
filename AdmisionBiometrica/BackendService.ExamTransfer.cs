using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AdmisionBiometrica;

public partial class BackendService
{
    internal async Task<JsonElement> ExamTransferAsync(string path, HttpMethod method, object? payload = null)
    {
        using var response = await SendTransferAsync(path, method,
            () => payload is null ? null : JsonContent.Create(payload), CancellationToken.None);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        return doc.RootElement.Clone();
    }

    internal async Task<(string Inscritos, string Fotos, string Huellas, string Imagenes, string Operadores)> DownloadOfflineBundleAsync(int pid, string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        using var response = await SendTransferAsync($"{pid}/paquete-local", HttpMethod.Post, () => null, timeout.Token);
        string temp = path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            await using (var file = File.Create(temp))
                await response.Content.CopyToAsync(file, timeout.Token);
            File.Move(temp, path, overwrite: true);
            return (Count("X-Exam-Candidates"), Count("X-Exam-Photos"), Count("X-Exam-Fingerprints"),
                Count("X-Exam-Fingerprint-Images"), Count("X-Exam-Operators"));
        }
        finally { File.Delete(temp); }

        string Count(string header) => response.Headers.TryGetValues(header, out var values) ? values.First() : "—";
    }

    internal async Task<JsonElement> UploadExamResultsAsync(int pid, string user, string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        using var response = await SendTransferAsync($"{pid}/resultados", HttpMethod.Post, () =>
        {
            var form = new MultipartFormDataContent();
            form.Add(new StringContent(user), "operador");
            form.Add(new StreamContent(File.OpenRead(path)), "archivo", Path.GetFileName(path));
            return form;
        }, timeout.Token);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
        return doc.RootElement.Clone();
    }

    private async Task<HttpResponseMessage> SendTransferAsync(string path, HttpMethod method,
        Func<HttpContent?> content, CancellationToken token)
    {
        await EnsureExamSessionAsync();
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(method, $"{_baseUrl}/v2/exam-transfer/{path}") { Content = content() };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", App.ExamToken);
            AddDesktopKey(request.Headers);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(30));
            var response = await _examHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                if (attempt != 0 || response.StatusCode != HttpStatusCode.Unauthorized)
                    throw new InvalidOperationException(ExtraerError(await response.Content.ReadAsStringAsync(timeout.Token),
                        (int)response.StatusCode, incluirCodigo: false));
            }
            await EnsureExamSessionAsync(force: true);
        }
        throw new InvalidOperationException("La sesión de examen expiró.");
    }
}
