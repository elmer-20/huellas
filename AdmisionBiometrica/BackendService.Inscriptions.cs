using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace AdmisionBiometrica;

public sealed record DatosInscripcion(string Nombre, string Estado, string Programa = "",
    string Modalidad = "", string Area = "", string Sexo = "")
{
    public bool Confirmada => Estado.Equals("INSCRITO", StringComparison.OrdinalIgnoreCase);
}

public partial class BackendService
{
    public static bool EsEtapaInscripcion(string? etapa) =>
        string.Equals(etapa?.Trim(), "Inscripción", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(etapa?.Trim(), "Inscripcion", StringComparison.OrdinalIgnoreCase);

    public async Task<Dictionary<string, DatosInscripcion>> GetInscripcionesAsync(int procesoId) =>
        LeerInscripciones(await ExamGetAsync($"{procesoId}/inscripciones"));

    public async Task<bool> EstaInscritoAsync(int procesoId, string dni)
    {
        var result = await ExamGetAsync($"{procesoId}/inscripciones/{Uri.EscapeDataString(dni)}");
        return string.Equals(result.GetProperty("estado").GetString(), "INSCRITO", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<DatosInscripcion> ConsultarDatosInscripcionAsync(int procesoId, string dni)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{ADMISION_URL}/api/v1/inscripciones/consulta-dni");
        if (!string.IsNullOrWhiteSpace(_authToken))
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _authToken);
        request.Content = new StringContent(JsonSerializer.Serialize(new { id_proceso = procesoId, nro_doc = dni }),
            System.Text.Encoding.UTF8, "application/json");
        using var response = await _httpAdmision.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Consulta de inscripción respondió HTTP {(int)response.StatusCode}: {body}");
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("La consulta de inscripción devolvió un formato inesperado.");
        foreach (var row in rows.EnumerateArray())
        {
            var returnedDni = ReadAdmissionField(row, "dni");
            if (!string.Equals(returnedDni, dni, StringComparison.Ordinal)) continue;
            return new DatosInscripcion(
                ReadAdmissionField(row, "nombre"), ReadAdmissionField(row, "estado"),
                ReadAdmissionField(row, "programa"), ReadAdmissionField(row, "modalidad"),
                ReadAdmissionField(row, "area"), ReadAdmissionField(row, "sexo"));
        }
        return new DatosInscripcion("", "NO INSCRITO");
    }

    private static string ReadAdmissionField(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : "";

    private static Dictionary<string, DatosInscripcion> LeerInscripciones(JsonElement json) =>
        json.GetProperty("data").EnumerateArray().ToDictionary(
            fila => fila.GetProperty("nro_doc").GetString()!,
            fila => new DatosInscripcion(fila.GetProperty("nombre").GetString()!, fila.GetProperty("estado").GetString()!),
            StringComparer.Ordinal);

    public async Task<int> ActualizarInscritosAsync(ActiveProcess proceso, string[] documentos)
    {
        var resultados = LeerInscripciones(await ExamPostAsync($"{proceso.Id}/inscripciones", new { nro_docs = documentos }));
        await App.Sqlite.GuardarConsultaInscritosAsync(proceso.Id, documentos, resultados);
        return resultados.Values.Count(resultado => resultado.Confirmada);
    }
}
