using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AdmisionBiometrica;

internal static class ImportChecks
{
    private sealed class Api : HttpMessageHandler
    {
        public readonly ConcurrentDictionary<string, string> Saved = new();
        public readonly TaskCompletionSource<bool> Rejected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ThrottleAll;
        public bool FailOne;
        public bool SawAuthorizedImport;
        private int _posts;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/v2/processes") return Json(new[] { new { id = 9, codigo = "37", nombre = "Prueba", estado = "activo" } });
            if (path == "/v2/persons")
            {
                string dni = Uri.UnescapeDataString(request.RequestUri.Query.Split('=')[1]);
                var rows = Saved.Keys.Any(k => k.StartsWith(dni + "|"))
                    ? new object[] { new { id = int.Parse(dni), documento = dni } } : Array.Empty<object>();
                return Json(new { data = rows });
            }
            if (path.StartsWith("/v2/persons/"))
            {
                string dni = path.Split('/').Last();
                var prints = Saved.Keys.Where(k => k.StartsWith(dni + "|")).Select(k => new {
                    id = k.EndsWith("derecha") ? 1 : 2, proceso_id = 9, etapa = "Inscripción",
                    mano = k.Split('|')[1], dedo = "indice", estado_consistencia = "consistente", fecha_creacion = "2026-01-01" });
                return Json(new { nombres = "", apellidos = "", huellas = prints });
            }
            if (path == "/v2/enroll")
            {
                if (request.Headers.Contains("X-Biometric-Import") && request.Headers.Authorization?.Parameter == "import-check-session")
                    SawAuthorizedImport = true;
                int count = Interlocked.Increment(ref _posts);
                if (ThrottleAll || count == 101)
                {
                    Rejected.TrySetResult(true);
                    var response = Json(new { error = "rate limit" }, HttpStatusCode.TooManyRequests);
                    response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(ThrottleAll ? 60 : 0));
                    return response;
                }
                if (FailOne && count == 1) return Json(new { error = "imagen invalida" }, HttpStatusCode.UnprocessableEntity);
                string body = await request.Content!.ReadAsStringAsync(cancellation);
                string Field(string name) => Regex.Match(body, "name=\"?" + name + "\"?\\r\\n\\r\\n([^\\r]+)").Groups[1].Value;
                string dni = Field("documento"), hand = Field("mano");
                if (dni.Length != 8 || hand.Length == 0) throw new Exception("El reintento perdió el multipart.");
                Saved[dni + "|" + hand] = body;
                return Json(new { estado = "pendiente" }, HttpStatusCode.Created);
            }
            throw new Exception("Ruta de prueba inesperada: " + path);
        }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    }

    private static async Task<JsonElement> Finish(BackendService backend, string task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            using var status = JsonDocument.Parse(await backend.GetImportStatusAsync(task));
            if (status.RootElement.GetProperty("status").GetString() != "running") return status.RootElement.Clone();
            await Task.Delay(20);
        }
        throw new Exception("La importación no finalizó en la prueba.");
    }

    private static async Task<string> Start(BackendService backend, string folder)
    {
        using var result = JsonDocument.Parse(await backend.ImportFolderAsync(folder, 37, etapa: "Inscripción"));
        return result.RootElement.GetProperty("task_id").GetString()!;
    }

    public static async Task Run()
    {
        App.UserRol = 1;
        string previousToken = App.ExamToken;
        App.ExamToken = "import-check-session";
        string folder = Path.Combine(Path.GetTempPath(), "biometric-import-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            for (int n = 0; n < 55; n++)
                foreach (string side in new[] { "", "x" })
                    await File.WriteAllBytesAsync(Path.Combine(folder, (10000000 + n) + side + ".png"), new byte[] { 1, 2, 3 });
            var faces = Path.Combine(folder, "faces");
            Directory.CreateDirectory(faces);
            await File.WriteAllBytesAsync(Path.Combine(faces, "99999999.jpg"), new byte[] { 1, 2, 3 });
            var (right, left) = FingerprintImportFiles.Read(folder);
            if (right.Count != 55 || left.Count != 55) throw new Exception("Las fotos no deben importarse como huellas.");
            var duplicateFolder = Path.Combine(folder, "otra-etapa");
            Directory.CreateDirectory(duplicateFolder);
            string duplicate = Path.Combine(duplicateFolder, "10000000.png");
            await File.WriteAllBytesAsync(duplicate, new byte[] { 4, 5, 6 });
            bool rejectedDuplicate = false;
            try { FingerprintImportFiles.Read(folder); } catch (Exception) { rejectedDuplicate = true; }
            if (!rejectedDuplicate) throw new Exception("No se deben reemplazar capturas de otra etapa silenciosamente.");
            File.Delete(duplicate); Directory.Delete(duplicateFolder);
            var api = new Api();
            using (var backend = new BackendService("http://import-check", api))
            {
                var result = await Finish(backend, await Start(backend, folder));
                if (api.Saved.Count != 110 || result.GetProperty("subidas").GetInt32() != 110
                    || result.GetProperty("errores").GetInt32() != 0 || result.GetProperty("detalles").GetArrayLength() != 110)
                    throw new Exception("La importación debe superar 50 personas, reintentar el 429 y conservar todo el detalle.");
                if (!api.SawAuthorizedImport) throw new Exception("La carga debe enviar la sesión del administrador en el modo de importación.");
                result = await Finish(backend, await Start(backend, folder));
                if (result.GetProperty("omitidas").GetInt32() != 110 || result.GetProperty("subidas").GetInt32() != 0 || api.Saved.Count != 110)
                    throw new Exception("Reanudar una carga no debe duplicar las huellas existentes.");
            }
            var throttled = new Api { ThrottleAll = true };
            using (var backend = new BackendService("http://import-check", throttled))
            {
                string task = await Start(backend, folder);
                await throttled.Rejected.Task.WaitAsync(TimeSpan.FromSeconds(5));
                backend.CancelImportTask(task);
                var result = await Finish(backend, task);
                if (result.GetProperty("status").GetString() != "cancelled") throw new Exception("Detener debe cancelar la espera de Retry-After.");
            }
            var failing = new Api { FailOne = true };
            using (var backend = new BackendService("http://import-check", failing))
            {
                var result = await Finish(backend, await Start(backend, folder));
                if (result.GetProperty("fallidas").GetInt32() != 1 || result.GetProperty("errores").GetInt32() != 1)
                    throw new Exception("Una mano fallida debe contarse aunque la otra mano se haya subido.");
            }
            Console.WriteLine("Importación: 55 personas/110 huellas, reintento 429, reanudación sin duplicados, cancelación y errores parciales OK.");
        }
        finally
        {
            App.ExamToken = previousToken;
            // Solo borrar archivos generados en esta carpeta temporal concreta, sin borrado recursivo.
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.Delete(file);
            foreach (var dir in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories).OrderByDescending(p => p.Length)) Directory.Delete(dir);
            Directory.Delete(folder);
        }
    }
}
