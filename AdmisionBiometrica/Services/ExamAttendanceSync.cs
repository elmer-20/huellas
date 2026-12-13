using System.Net.Http;
using System.Text.Json;

namespace AdmisionBiometrica.Services;

internal sealed class ExamAttendanceSync(BackendService backend, SqliteService local)
{
    internal async Task<(int Sent, int Received, List<string> Errors)> SyncAsync(int processId, string operatorEmail)
    {
        int sent = 0;
        int received = 0;
        var errors = new List<string>();
        try
        {
            long sequence = 0;
            while (await local.GetNextExamAttendanceAsync(operatorEmail, processId, sequence) is { } pending)
            {
                sequence = pending.Sequence;
                try
                {
                    await SendAsync(pending);
                    sent++;
                }
                catch (Exception ex) when (ex is not HttpRequestException and not OperationCanceledException)
                {
                    errors.Add($"Asistencia pendiente ({pending.Dni}). {ex.Message}");
                }
            }
        }
        catch (Exception ex) { errors.Add($"No se completó la subida de asistencias. {ex.Message}"); }

        try
        {
            var versions = await local.GetExamCaptureVersionsAsync(processId);
            int? after = 0;
            while (after is int cursor)
            {
                var page = await backend.ExamGetAsync($"{processId}/attendance-captures?after={cursor}");
                var missing = page.GetProperty("data").EnumerateArray()
                    .Where(row => versions.GetValueOrDefault(Text(row, "dni")) != Text(row, "control_id"));
                foreach (var batch in missing.Chunk(4))
                {
                    var downloads = batch.Select(row => DownloadAsync(processId, row)).ToArray();
                    try { await Task.WhenAll(downloads); }
                    finally { received += downloads.Count(task => task.IsCompletedSuccessfully); }
                }
                var next = page.GetProperty("next");
                after = next.ValueKind == JsonValueKind.Number ? next.GetInt32() : null;
            }
        }
        catch (Exception ex) { errors.Add($"No se completó la descarga de asistencias. {ex.Message}"); }

        return (sent, received, errors);
    }

    internal async Task SendAsync(SqliteService.PendingExamAttendance pending)
    {
        var result = await backend.ExamPostAsync($"{pending.ProcessId}/manual-attendance/sync", new
        {
            dni = pending.Dni,
            captura_id = pending.Id,
            capturada_en = pending.Date,
            captura_b64 = Convert.ToBase64String(pending.Capture)
        });
        if (!result.GetProperty("ya_registrada").GetBoolean() || result.GetProperty("captura_actualizada").GetBoolean())
        {
            await local.SaveExamCaptureAsync(pending.ProcessId, pending.Dni, result.GetProperty("id").GetInt32(),
                "derecha", "no_declarado", pending.Date, "validacion_manual", pending.Capture, pending.Id);
        }
        await local.RemovePendingExamAttendanceAsync(pending);
    }

    private async Task DownloadAsync(int processId, JsonElement row)
    {
        string dni = Text(row, "dni");
        string controlId = Text(row, "control_id");
        var result = await backend.ExamGetAsync($"postulantes/{Uri.EscapeDataString(dni)}/capturas/{Uri.EscapeDataString(controlId)}");
        await local.SaveExamCaptureAsync(processId, dni, row.GetProperty("id").GetInt32(),
            Text(row, "mano"), Text(row, "dedo"), Text(row, "fecha"), Text(row, "condicion"),
            result.GetProperty("captura_b64").GetBytesFromBase64(), controlId);
    }

    private static string Text(JsonElement row, string key) => row.GetProperty(key).GetString() ?? "";
}
