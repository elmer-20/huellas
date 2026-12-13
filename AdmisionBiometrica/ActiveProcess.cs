using System.Text.Json;

namespace AdmisionBiometrica;

/// <summary>The canonical process ID from Admision's get-procesos endpoint.</summary>
public sealed record ActiveProcess(int Id, string Code, string Name)
{
    public static ActiveProcess? Current { get; internal set; }
    public static ActiveProcess Required => Current ?? throw new InvalidOperationException("Seleccione el proceso en la barra lateral.");
    public override string ToString() => Name;

    public static async Task<List<ActiveProcess>> LoadAsync(BackendService backend)
    {
        List<ActiveProcess> items;
        try
        {
            using var doc = JsonDocument.Parse(await backend.GetProcesosV2Async());
            items = doc.RootElement.EnumerateArray()
                .Where(p => !p.TryGetProperty("estado", out var state) || state.GetString() == "activo")
                .Select(p => new ActiveProcess(p.GetProperty("id").GetInt32(),
                    p.GetProperty("codigo").ToString(), p.GetProperty("nombre").GetString() ?? ""))
                .ToList();
            foreach (var p in items)
                await App.Sqlite.UpsertProcesoAsync(p.Id, p.Code, p.Name, "activo", fromServer: true);
        }
        catch
        {
            await App.Sqlite.NormalizeProcessIdsAsync();
            var local = await App.Sqlite.GetProcesosAsync();
            items = local.Where(p => p.GetValueOrDefault("estado")?.ToString() != "archivado")
                .Select(p => new ActiveProcess(Convert.ToInt32(p["id"]), p["codigo"]?.ToString() ?? "",
                    p["nombre"]?.ToString() ?? "")).ToList();
        }
        return items.OrderByDescending(p => p.Id).ToList();
    }
}
