using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace AdmisionBiometrica.Views;

public partial class PostulantesView : UserControl
{
    private readonly BackendService _backend;
    private int _procesoId = 0; // 0 = todos
    private System.Collections.Generic.List<Dictionary<string, object?>> _todos = new();
    private System.Collections.Generic.List<Dictionary<string, object?>> _filtrada = new();
    private int _page = 0;
    private const int PageSize = 50;
    private bool _consultandoInscritos;
    private sealed record HuellasDownloadCheckpoint(string Destination, int ProcessId, int NextOffset,
        int Total, int Saved, int WithPrints, int Errors);

    public PostulantesView(BackendService backend)
    {
        InitializeComponent();
        _backend = backend;
        if (App.UserRol != 1)
        {
            BtnConsultarInscritos.Visibility = Visibility.Collapsed;
            BtnActualizarDatos.Visibility = Visibility.Collapsed;
            BtnSubir.Visibility = Visibility.Collapsed;
            BtnSync.Visibility = Visibility.Collapsed;
            BtnDownloadPrints.Visibility = Visibility.Collapsed;
            ColAcciones.Visibility = Visibility.Collapsed;
        }
        Loaded += async (_, _) =>
        {
            await CargarProcesosAsync();
            await LoadDataAsync();
        };
    }

    private Task CargarProcesosAsync()
    {
        var process = ActiveProcess.Required;
        _procesoId = process.Id;
        CmbProceso.Items.Clear();
        CmbProceso.Items.Add(new ComboBoxItemProceso { Value = process.Id, Label = process.Name });
        CmbProceso.SelectedIndex = 0;
        return Task.CompletedTask;
    }

    private async void CmbProceso_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbProceso.SelectedItem is ComboBoxItemProceso sel) { _procesoId = sel.Value; await LoadDataAsync(); }
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        await LoadDataAsync();
    }

    private async void BtnDownloadPrints_Click(object sender, RoutedEventArgs e)
    {
        if (App.UserRol != 1 || BtnDownloadPrints.IsEnabled == false) return;
        var process = ActiveProcess.Required;
        if (process.Id != _procesoId)
        {
            MessageBox.Show("Seleccione un proceso activo antes de descargar las huellas.", "Descargar huellas",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Seleccione dónde crear la carpeta huellas_" + process.Code };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        var folderName = "huellas_" + string.Concat(process.Code.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
        var destination = System.IO.Path.Combine(dialog.FolderName, folderName);
        if (System.IO.Directory.Exists(destination) &&
            MessageBox.Show($"La carpeta ya existe. Se sobrescribirán los archivos con el mismo DNI y las demás imágenes se conservarán.\n\n{destination}",
                "Descargar huellas", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        BtnDownloadPrints.IsEnabled = false;
        var originalContent = BtnDownloadPrints.Content;
        int saved = 0, failures = 0, withPrints = 0, total = 0, offset = 0;
        var stateDirectory = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AdmisionBiometrica", "descargas-huellas");
        var pathHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(System.IO.Path.GetFullPath(destination).ToUpperInvariant())));
        var statePath = System.IO.Path.Combine(stateDirectory, $"{process.Id}-{pathHash}.json");
        try
        {
            System.IO.Directory.CreateDirectory(destination);
            if (System.IO.File.Exists(statePath))
            {
                try
                {
                    var checkpoint = JsonSerializer.Deserialize<HuellasDownloadCheckpoint>(
                        await System.IO.File.ReadAllTextAsync(statePath));
                    if (checkpoint is not null && checkpoint.Destination == destination &&
                        checkpoint.ProcessId == process.Id && checkpoint.NextOffset > 0 &&
                        MessageBox.Show($"Se encontró una descarga interrumpida en {checkpoint.NextOffset:N0} postulantes. ¿Desea reanudarla?",
                            "Reanudar descarga", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    {
                        offset = checkpoint.NextOffset;
                        total = checkpoint.Total;
                        saved = checkpoint.Saved;
                        withPrints = checkpoint.WithPrints;
                        failures = checkpoint.Errors;
                    }
                    else
                        System.IO.File.Delete(statePath);
                }
                catch { System.IO.File.Delete(statePath); }
            }

            const int pageSize = 100;
            while (true)
            {
                if (total > 0 && offset >= total) break;
                JsonElement page = default;
                Exception? lastPageError = null;
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    try
                    {
                        page = await _backend.ExamGetAsync(
                            $"{process.Id}/enrollment-fingerprints?offset={offset}&limit={pageSize}");
                        lastPageError = null;
                        break;
                    }
                    catch (Exception ex)
                    {
                        lastPageError = ex;
                        if (attempt < 5)
                        {
                            BtnDownloadPrints.Content = $"Reintentando lote {offset / pageSize + 1}/6";
                            await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 << attempt)));
                        }
                    }
                }
                if (lastPageError is not null) throw new IOException("No se pudo descargar un lote después de 6 intentos.", lastPageError);

                int pageTotal = page.GetProperty("total").GetInt32();
                if (offset > 0 && total != 0 && pageTotal != total)
                {
                    offset = saved = withPrints = failures = 0;
                    total = pageTotal;
                    page = await _backend.ExamGetAsync(
                        $"{process.Id}/enrollment-fingerprints?offset=0&limit={pageSize}");
                }
                total = page.GetProperty("total").GetInt32();
                var items = page.GetProperty("data");
                int pageSaved = 0, pageWithPrints = 0, pageErrors = 0;
                foreach (var item in items.EnumerateArray())
                {
                    var dni = item.GetProperty("dni").GetString() ?? "";
                    if (dni.Length != 8 || !dni.All(char.IsAsciiDigit)) { pageErrors++; continue; }
                    bool hasImage = false;
                    foreach (var (field, suffix) in new[] { ("derecha", ""), ("izquierda", "x") })
                    {
                        if (!item.TryGetProperty(field, out var encoded) || encoded.ValueKind != JsonValueKind.String)
                            continue;
                        var bytes = Convert.FromBase64String(encoded.GetString()!);
                        if (bytes.Length == 0) continue;
                        var file = System.IO.Path.Combine(destination, dni + suffix + ".png");
                        Exception? writeError = null;
                        for (int attempt = 0; attempt < 3; attempt++)
                        {
                            try
                            {
                                await System.IO.File.WriteAllBytesAsync(file, bytes);
                                pageSaved++;
                                hasImage = true;
                                writeError = null;
                                break;
                            }
                            catch (Exception ex)
                            {
                                writeError = ex;
                                if (attempt < 2) await Task.Delay(TimeSpan.FromSeconds(attempt + 1));
                            }
                        }
                        if (writeError is not null) pageErrors++;
                    }
                    if (hasImage) pageWithPrints++;
                }

                if (pageErrors > 0)
                    throw new IOException($"No se pudieron guardar {pageErrors} archivos del lote {offset / pageSize + 1}. Se puede reanudar la descarga.");
                saved += pageSaved;
                withPrints += pageWithPrints;
                failures += pageErrors;
                offset += pageSize;
                System.IO.Directory.CreateDirectory(stateDirectory);
                var nextCheckpoint = new HuellasDownloadCheckpoint(destination, process.Id, offset, total, saved, withPrints, failures);
                var checkpointTemp = statePath + ".tmp";
                await System.IO.File.WriteAllTextAsync(checkpointTemp, JsonSerializer.Serialize(nextCheckpoint));
                System.IO.File.Move(checkpointTemp, statePath, overwrite: true);

                int processed = Math.Min(offset, total);
                BtnDownloadPrints.Content = $"Descargando {processed:N0}/{total:N0}";
                TxtCount.Text = $"Descargando huellas: {processed:N0}/{total:N0} postulantes";
                if (offset >= total) break;
            }

            if (System.IO.File.Exists(statePath)) System.IO.File.Delete(statePath);
            var savedNames = System.IO.Directory.EnumerateFiles(destination)
                .Select(System.IO.Path.GetFileName)
                .Where(name => name is not null && System.Text.RegularExpressions.Regex.IsMatch(
                    name, @"^[0-9]{8}x?\.png$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                .ToArray();
            saved = savedNames.Length;
            withPrints = savedNames.Select(name => name!.Substring(0, 8)).Distinct(StringComparer.Ordinal).Count();
            MessageBox.Show($"Descarga terminada en:\n{destination}\n\nPostulantes con huellas: {withPrints:N0}\nArchivos guardados: {saved:N0}\nErrores: {failures:N0}",
                "Descargar huellas", MessageBoxButton.OK,
                failures == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"La descarga se interrumpió. Los archivos ya guardados permanecen en:\n{destination}\n\nGuardados: {saved:N0}\nErrores: {failures:N0}\n\n{ex.Message}",
                "Descargar huellas", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnDownloadPrints.IsEnabled = true;
            BtnDownloadPrints.Content = originalContent;
            TxtCount.Text = $"{_todos.Count} postulante(s)";
        }
    }

    private async void BtnConsultarInscritos_Click(object sender, RoutedEventArgs e)
    {
        if (App.UserRol != 1 || _consultandoInscritos || !IsVisible || ActiveProcess.Current is not { } proceso ||
            proceso.Id != _procesoId) return;
        _consultandoInscritos = true;
        BtnConsultarInscritos.IsEnabled = false;
        var consultaAnterior = BtnConsultarInscritos.ToolTip;
        int consultados = 0, confirmados = 0, fallidos = 0;
        try
        {
            await LoadDataAsync();
            var documentos = _todos.Select(p => p.GetValueOrDefault("documento")?.ToString()?.Trim() ?? "")
                .Where(dni => dni.Length == 8 && dni.All(c => c is >= '0' and <= '9'))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            foreach (var lote in documentos.Chunk(40))
            {
                if (!IsLoaded || !IsVisible || ActiveProcess.Current?.Id != proceso.Id) return;
                BtnConsultarInscritos.Content = $"Consultados {consultados}/{documentos.Length}";
                var respuestas = await Task.WhenAll(lote.Select(async dni =>
                {
                    try { return (Dni: dni, Datos: await _backend.ConsultarDatosInscripcionAsync(proceso.Id, dni), Error: false); }
                    catch { return (Dni: dni, Datos: (DatosInscripcion?)null, Error: true); }
                }));
                var correctas = respuestas.Where(x => !x.Error && x.Datos is not null).ToArray();
                fallidos += respuestas.Count(x => x.Error);
                if (correctas.Length > 0)
                {
                    var resultados = correctas.ToDictionary(x => x.Dni, x => x.Datos!, StringComparer.Ordinal);
                    await App.Sqlite.GuardarConsultaInscritosAsync(proceso.Id, correctas.Select(x => x.Dni).ToArray(), resultados);
                    foreach (var row in _todos)
                    {
                        var dni = row.GetValueOrDefault("documento")?.ToString()?.Trim() ?? "";
                        if (resultados.TryGetValue(dni, out var datos)) AplicarDatosInscripcion(row, datos);
                    }
                    consultados += correctas.Length;
                    confirmados += correctas.Count(x => x.Datos!.Confirmada);
                }
            }

            var resumen = documentos.Length == 0 ? "No hay DNI válidos para consultar en este proceso."
                : $"Consultas completadas: {consultados}. Inscritos: {confirmados}. Sin respuesta: {fallidos}. Los datos recibidos quedaron guardados para uso local.";
            consultaAnterior = resumen;
            MessageBox.Show(resumen, "Actualizar inscritos", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            var detalle = ex is OperationCanceledException ? "Admisión tardó demasiado en responder." : ex.Message;
            var resumen = $"Consultas guardadas: {consultados}; inscritos: {confirmados}; sin respuesta: {fallidos}. {detalle}";
            consultaAnterior = resumen;
            MessageBox.Show(resumen, "Actualizar inscritos", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            try
            {
                if (consultados > 0 && IsLoaded && ActiveProcess.Current?.Id == proceso.Id)
                {
                    await CargarEstadosInscripcionAsync(_todos);
                    RenderPage();
                }
            }
            finally
            {
                _consultandoInscritos = false;
                BtnConsultarInscritos.IsEnabled = true;
                BtnConsultarInscritos.Content = "Actualizar inscritos";
                BtnConsultarInscritos.ToolTip = consultaAnterior;
            }
        }
    }

    private async Task CargarEstadosInscripcionAsync(List<Dictionary<string, object?>> postulantes)
    {
        var estados = await App.Sqlite.GetEstadosInscripcionAsync(_procesoId);
        foreach (var postulante in postulantes)
        {
            var dni = postulante.GetValueOrDefault("documento")?.ToString()?.Trim() ?? "";
            var consultado = estados.TryGetValue(dni, out var datos);
            postulante["estado_inscripcion"] = !consultado ? "Sin consultar"
                : datos!.Estado.Length > 0 ? datos.Estado : "Sin confirmación";
            postulante["nombre_inscripcion"] = datos?.Nombre ?? "";
            if (datos is not null) AplicarDatosInscripcion(postulante, datos);
        }
    }

    private static void AplicarDatosInscripcion(Dictionary<string, object?> postulante, DatosInscripcion datos)
    {
        postulante["estado_inscripcion"] = string.IsNullOrWhiteSpace(datos.Estado) ? "Sin confirmación" : datos.Estado;
        postulante["nombre_inscripcion"] = datos.Nombre;
        postulante["programa_inscripcion"] = datos.Programa;
        postulante["modalidad_inscripcion"] = datos.Modalidad;
        postulante["area_inscripcion"] = datos.Area;
        postulante["sexo_inscripcion"] = datos.Sexo;
    }

    private async Task<(int proc, int pers, int hue)> PullIncrementalAsync()
    {
        int nProc = 0, nPers = 0, nHue = 0;
        string? since = null;
        try { since = await App.Sqlite.GetSyncCursorAsync(); } catch { }
        while (true)
        {
            var json = await _backend.GetSyncAsync(since, 500);
            var root = System.Text.Json.JsonDocument.Parse(json).RootElement;
            string? cursor = root.TryGetProperty("cursor", out var cc) ? cc.GetString() : null;
            if (root.TryGetProperty("procesos", out var procs) && procs.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var p in procs.EnumerateArray())
                {
                    int id = p.TryGetProperty("id", out var pid) ? pid.GetInt32() : 0;
                    if (id == 0) continue;
                    await App.Sqlite.UpsertProcesoAsync(id, p.TryGetProperty("codigo", out var c) ? c.GetString() ?? "" : "", p.TryGetProperty("nombre", out var n) ? n.GetString() ?? "" : "", p.TryGetProperty("estado", out var e) ? e.GetString() ?? "activo" : "activo", fromServer: true);
                    nProc++;
                }
            if (root.TryGetProperty("personas", out var pers) && pers.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var p in pers.EnumerateArray())
                {
                    string docu = p.TryGetProperty("documento", out var d) ? d.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(docu)) continue;
                    await App.Sqlite.UpsertPostulanteAsync(docu, p.TryGetProperty("nombres", out var nn) ? nn.GetString() ?? "" : "", p.TryGetProperty("apellidos", out var aa) ? aa.GetString() ?? "" : "", 0, fromServer: true);
                    nPers++;
                }
            int batchHue = 0;
            if (root.TryGetProperty("huellas", out var hues) && hues.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var h in hues.EnumerateArray())
                {
                    string docu = h.TryGetProperty("documento", out var dd) ? dd.GetString() ?? "" : "";
                    string mano = h.TryGetProperty("mano", out var mm) ? mm.GetString() ?? "" : "";
                    string dedo = h.TryGetProperty("dedo", out var de) ? de.GetString() ?? "" : "";
                    int pid = h.TryGetProperty("proceso_id", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.Number ? p.GetInt32() : 0;
                    string etapa = h.TryGetProperty("etapa", out var et) ? et.GetString() ?? "" : "";
                    string tpl = h.TryGetProperty("plantilla_b64", out var t) ? t.GetString() ?? "" : "";
                    string firma = h.TryGetProperty("firma", out var f) ? f.GetString() ?? "" : "";
                    string estado = h.TryGetProperty("estado_consistencia", out var ec) ? ec.GetString() ?? "consistente" : "consistente";
                    if (string.IsNullOrWhiteSpace(docu) || string.IsNullOrWhiteSpace(tpl)) continue;
                    if (!await App.Sqlite.HasHuellaAsync(docu, pid, etapa, mano, dedo))
                    {
                        await App.Sqlite.AddHuellaAsync(docu, pid, etapa, mano, dedo, estado, null, tpl, firma, syncState: "synced");
                        nHue++;
                    }
                    batchHue++;
                }
            if (!string.IsNullOrWhiteSpace(cursor)) { try { await App.Sqlite.SetSyncCursorAsync(cursor); } catch { } since = cursor; }
            if (batchHue == 0) break;
            if (root.TryGetProperty("huellas", out var h2) && h2.ValueKind == System.Text.Json.JsonValueKind.Array && h2.GetArrayLength() < 500) break;
        }
        return (nProc, nPers, nHue);
    }

    private async void BtnSync_Click(object sender, RoutedEventArgs e)
    {
        BtnSync.IsEnabled = false; BtnSync.Content = "Sincronizando...";
        string resumenExamen = "";
        try
        {
            BtnSync.Content = "Sincronizando asistencias...";
            var examen = await new Services.ExamAttendanceSync(_backend, App.Sqlite).SyncAsync(_procesoId, App.UserEmail);
            resumenExamen = $"Examen. Asistencias enviadas: {examen.Sent}. Capturas descargadas: {examen.Received}.";
            if (examen.Errors.Count > 0)
                resumenExamen += "\n" + string.Join("\n", examen.Errors);
            // Push primero: lo local pendiente antes de bajar
            BtnSync.Content = "Subiendo pendientes...";
            var (subidos, conflictos, fallidos) = await SubirPendientesAsync();
            var pendientes = await App.Sqlite.CountPendingOutboxAsync();
            string resumen = $"Huellas de registro. Subidas: {subidos}. Conflictos: {conflictos}. Fallidas: {fallidos}. Pendientes: {pendientes}.\n{resumenExamen}";
            bool subidaIncompleta = conflictos > 0 || fallidos > 0 || pendientes > 0 || examen.Errors.Count > 0;
            var iconoSync = subidaIncompleta ? MessageBoxImage.Warning : MessageBoxImage.Information;
            // Pull incremental por cursor (solo lo nuevo por dispositivo)
            bool incOk = false;
            try
            {
                BtnSync.Content = "Pull incremental...";
                var (np, npe, nh) = await PullIncrementalAsync();
                await App.Sqlite.LogAsync("sync_incremental", "", $"proc {np} pers {npe} huellas {nh}");
                incOk = true;
                if (np == 0 && npe == 0 && nh == 0)
                {
                    await App.Sqlite.LogAsync("sync", "", "sin cambios");
                    MessageBox.Show("Sin cambios nuevos en procesos, postulantes o huellas de registro.\n" + resumen, "Sincronizar", MessageBoxButton.OK, iconoSync);
                    await LoadDataAsync();
                    return;
                }
            } catch (Exception exInc) { System.Diagnostics.Debug.WriteLine($"incremental: {exInc.Message}"); }
            if (incOk)
            {
                // El incremental ya trajo todo: saltar el pull completo legacy (recorría 11k huellas)
                await App.Sqlite.LogAsync("sync", "", "incremental ok, sin full-pull");
                MessageBox.Show("Descarga incremental completada.\n" + resumen, "Sincronizar", MessageBoxButton.OK, iconoSync);
                await LoadDataAsync();
                return;
            }
            BtnSync.Content = "Pull completo (fallback)...";
            // Pull: backend -> SQLite (procesos y postulantes)
            var jsonProc = await _backend.GetProcesosV2Async();
            var arr = System.Text.Json.JsonDocument.Parse(jsonProc).RootElement;
            foreach (var p in arr.EnumerateArray())
            {
                int id = p.TryGetProperty("id", out var pid) ? pid.GetInt32() : 0;
                string codigo = p.TryGetProperty("codigo", out var c) ? c.GetString()??"" : "";
                string nombre = p.TryGetProperty("nombre", out var n) ? n.GetString()??"" : "";
                string estado = p.TryGetProperty("estado", out var es) ? es.GetString()??"activo" : "activo";
                if (id!=0) await App.Sqlite.UpsertProcesoAsync(id, codigo, nombre, estado, fromServer: true);
            }
            var allSync = await FetchAllServerAsync();
            foreach (var it in allSync)
            {
                string docu = it.GetValueOrDefault("documento")?.ToString() ?? "";
                string nom = it.GetValueOrDefault("nombres")?.ToString() ?? "";
                string ape = it.GetValueOrDefault("apellidos")?.ToString() ?? "";
                if (!string.IsNullOrWhiteSpace(docu)) await App.Sqlite.UpsertPostulanteAsync(docu, nom, ape, _procesoId, fromServer: true);
            }
            // Huellas en 2 fases: 1) consulta metadatos (rápido), 2) ejecuta solo faltantes en paralelo
            try
            {
                int cnt = 0;
                const int hLimit = 100;
                // Fase 1: juntar metadatos de todas las páginas
                var metas = new System.Collections.Generic.List<(string docu, string mano, string dedo, int pid, string etapa, int hid)>();
                {
                    int hOff = 0, hTotal = int.MaxValue;
                    while (hOff < hTotal)
                    {
                        string jsonH;
                        try { jsonH = await _backend.GetHuellasAsync(hLimit, hOff); }
                        catch { break; }
                        using var docH = System.Text.Json.JsonDocument.Parse(jsonH);
                        var rootH = docH.RootElement;
                        if (rootH.TryGetProperty("total", out var ht) && ht.ValueKind == JsonValueKind.Number)
                            hTotal = ht.GetInt32();
                        if (!rootH.TryGetProperty("data", out var dataH) || dataH.ValueKind != JsonValueKind.Array)
                            break;
                        int nH = 0;
                        foreach (var h in dataH.EnumerateArray())
                        {
                            nH++;
                            string docu = h.TryGetProperty("documento", out var dd) ? dd.GetString() ?? "" : "";
                            if (string.IsNullOrWhiteSpace(docu)) continue;
                            metas.Add((docu,
                                h.TryGetProperty("mano", out var mm) ? mm.GetString() ?? "" : "",
                                h.TryGetProperty("dedo", out var de) ? de.GetString() ?? "" : "",
                                h.TryGetProperty("proceso_id", out var p) && p.ValueKind != System.Text.Json.JsonValueKind.Null ? p.GetInt32() : 0,
                                h.TryGetProperty("etapa", out var et) ? et.GetString() ?? "" : "",
                                h.TryGetProperty("id", out var hidEl) ? hidEl.GetInt32() : 0));
                        }
                        if (nH == 0) break;
                        hOff += nH;
                        if (nH < hLimit) break;
                    }
                }
                // Fase 2: filtrar faltantes en local y descargar solo esos (4 en paralelo)
                var faltantes = new System.Collections.Generic.List<(string docu, string mano, string dedo, int pid, string etapa, int hid, bool soloImagen)>();
                foreach (var m in metas)
                {
                    if (m.hid == 0) continue;
                    if (!await App.Sqlite.HasHuellaAsync(m.docu, m.pid, m.etapa, m.mano, m.dedo))
                        faltantes.Add((m.docu, m.mano, m.dedo, m.pid, m.etapa, m.hid, false));
                    else if (!await App.Sqlite.HasHuellaImagenAsync(m.docu, m.pid, m.etapa, m.mano, m.dedo))
                        faltantes.Add((m.docu, m.mano, m.dedo, m.pid, m.etapa, m.hid, true));
                }
                BtnSync.Content = $"Sincronizando... 0/{faltantes.Count}";
                using var semH = new SemaphoreSlim(4);
                using var dbLockH = new SemaphoreSlim(1, 1);
                int doneH = 0;
                await Task.WhenAll(faltantes.Select(async f =>
                {
                    await semH.WaitAsync();
                    try
                    {
                        var img = await _backend.GetHuellaImagenAsync(f.hid);
                        if (img == null) return;
                        var dir = Services.DesktopStorage.FingerprintCache;
                        System.IO.Directory.CreateDirectory(dir);
                        var pp = System.IO.Path.Combine(dir, $"{f.hid}.png");
                        await Services.LocalCrypto.WriteEncryptedAsync(pp, img);
                        await dbLockH.WaitAsync();
                        try
                        {
                            if (f.soloImagen)
                                await App.Sqlite.BackfillHuellaImagenAsync(f.docu, f.pid, f.etapa, f.mano, f.dedo, pp);
                            else
                            {
                                var t = Services.LocalMatcherService.Extract(img);
                                var tpl = Services.LocalMatcherService.ToBase64(t);
                                await App.Sqlite.AddHuellaAsync(f.docu, f.pid, f.etapa, f.mano, f.dedo, "consistente", pp, tpl, Services.LocalMatcherService.ComputeFirma(tpl), syncState: "synced");
                            }
                            System.Threading.Interlocked.Increment(ref cnt);
                        }
                        finally { dbLockH.Release(); }
                    } catch { }
                    finally
                    {
                        semH.Release();
                        int d = System.Threading.Interlocked.Increment(ref doneH);
                        if (d % 10 == 0 || d == faltantes.Count)
                            await Dispatcher.InvokeAsync(() => { BtnSync.Content = $"Sincronizando... {d}/{faltantes.Count}"; });
                    }
                }));
                await App.Sqlite.LogAsync("sync_huellas", "", $"huellas sync {cnt} (de {metas.Count} consultadas)");
            } catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"sync huellas: {ex.Message}"); }
            await App.Sqlite.LogAsync("sync", "", $"sync proceso {_procesoId} ok");
            MessageBox.Show("Descarga completada.\n" + resumen, "Sincronizar", MessageBoxButton.OK, iconoSync);
            await LoadDataAsync();
        } catch (Exception ex){ MessageBox.Show($"Error al sincronizar: {ex.Message}\n{resumenExamen}", "Sincronizar", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { BtnSync.IsEnabled = true; BtnSync.Content = "🔄 Sincronizar"; }
    }

    private async Task LoadDataAsync()
    {
        _todos = new();
        LoadingState.Visibility = Visibility.Visible;
        EmptyState.Visibility = Visibility.Collapsed;
        DgPostulantes.Visibility = Visibility.Collapsed;

        try
        {
            var list = await FetchAllServerAsync();
            list.RemoveAll(p => !TieneEvidencia(p));
            try
            {
                var local = await App.Sqlite.GetPostulantesAsync(_procesoId);
                var huellasLocales = await App.Sqlite.GetDocumentosConHuellasAsync(_procesoId, soloPendientes: true);
                var vistos = new System.Collections.Generic.HashSet<string>(list.Select(x => x.GetValueOrDefault("documento")?.ToString() ?? ""));
                foreach (var l in local)
                {
                    string docLoc = l.GetValueOrDefault("documento")?.ToString() ?? "";
                    if (string.IsNullOrWhiteSpace(docLoc) || vistos.Contains(docLoc)) continue;
                    string fotoPath = l.GetValueOrDefault("foto_path")?.ToString() ?? "";
                    if (!huellasLocales.Contains(docLoc) && (string.IsNullOrWhiteSpace(fotoPath) || !System.IO.File.Exists(fotoPath))) continue;
                        list.Add(new Dictionary<string, object?> { ["documento"] = docLoc, ["nombres"] = l.GetValueOrDefault("nombres")?.ToString() ?? "", ["apellidos"] = l.GetValueOrDefault("apellidos")?.ToString() ?? "", ["proceso_id"] = l.GetValueOrDefault("proceso_id")?.ToString() ?? "", ["foto_url"] = null, ["sync_estado"] = l.GetValueOrDefault("sync_state")?.ToString() == "synced" ? "synced" : "pendiente" });
                }
            } catch { }
            await CargarEstadosInscripcionAsync(list);
            _todos = list;
            TxtCount.Text = $"{list.Count} postulante(s)";
            if (list.Count == 0)
            {
                EmptyState.Visibility = Visibility.Visible;
                DgPostulantes.Visibility = Visibility.Collapsed;
                DgPostulantes.ItemsSource = null;
            }
            else
                AplicarFiltro();
        }
        catch (Exception)
        {
            // Sin servidor: mostrar solo local
            try
            {
                var local = await App.Sqlite.GetPostulantesAsync(_procesoId);
                var huellasLocales = await App.Sqlite.GetDocumentosConHuellasAsync(_procesoId);
                var list = new System.Collections.Generic.List<Dictionary<string, object?>>();
                foreach (var l in local)
                {
                    string dni = l.GetValueOrDefault("documento")?.ToString() ?? "";
                    string fotoPath = l.GetValueOrDefault("foto_path")?.ToString() ?? "";
                    if (!huellasLocales.Contains(dni) && (string.IsNullOrWhiteSpace(fotoPath) || !System.IO.File.Exists(fotoPath))) continue;
                    list.Add(new Dictionary<string, object?> { ["documento"] = dni, ["nombres"] = l.GetValueOrDefault("nombres")?.ToString() ?? "", ["apellidos"] = l.GetValueOrDefault("apellidos")?.ToString() ?? "", ["foto_url"] = null, ["sync_estado"] = l.GetValueOrDefault("sync_state")?.ToString() == "synced" ? "synced" : "pendiente" });
                }
                await CargarEstadosInscripcionAsync(list);
                _todos = list;
                AplicarFiltro();
                TxtCount.Text += " (local)";
            }
            catch { EmptyState.Visibility = Visibility.Visible; }
        }
        finally
        {
            LoadingState.Visibility = Visibility.Collapsed;
        }
    }

    private async Task<System.Collections.Generic.List<Dictionary<string, object?>>> FetchAllServerAsync()
    {
        const int limit = 200;
        Task<string> GetPage(int offset) => _backend.GetPostulantesPorProcesoAsync(_procesoId, limit, offset);
        // Fase 1: primera página para saber el total
        var first = JsonDocument.Parse(await GetPage(0)).RootElement;
        int total = first.TryGetProperty("total", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetInt32() : 0;
        var list = new System.Collections.Generic.List<Dictionary<string, object?>>();
        if (first.TryGetProperty("data", out var d0) && d0.ValueKind == JsonValueKind.Array)
            foreach (var item in d0.EnumerateArray()) list.Add(MapPostulante(item));
        // Fase 2: resto de páginas en paralelo (4 conexiones)
        var offsets = new System.Collections.Generic.List<int>();
        for (int off = list.Count; off < total; off += limit) offsets.Add(off);
        using var sem = new SemaphoreSlim(4);
        var pages = new System.Collections.Concurrent.ConcurrentDictionary<int, System.Collections.Generic.List<Dictionary<string, object?>>>();
        await Task.WhenAll(offsets.Select(async off =>
        {
            await sem.WaitAsync();
            try
            {
                var pg = new System.Collections.Generic.List<Dictionary<string, object?>>();
                using var doc = JsonDocument.Parse(await GetPage(off));
                if (doc.RootElement.TryGetProperty("data", out var dd) && dd.ValueKind == JsonValueKind.Array)
                    foreach (var item in dd.EnumerateArray()) pg.Add(MapPostulante(item));
                pages[off] = pg;
            }
            finally { sem.Release(); }
        }));
        foreach (var off in offsets.OrderBy(o => o))
            if (pages.TryGetValue(off, out var pg)) list.AddRange(pg);
        return list;
    }

    private static Dictionary<string, object?> MapPostulante(JsonElement item)
    {
        var dict = new Dictionary<string, object?>();
        foreach (var prop in item.EnumerateObject())
        {
            dict[prop.Name] = prop.Value.ValueKind switch
            {
                JsonValueKind.Number => prop.Value.TryGetInt32(out var iv) ? iv : prop.Value.GetDouble(),
                JsonValueKind.String => prop.Value.GetString() ?? "",
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => prop.Value.ToString(),
            };
        }
        dict["foto_url"] = null;
        if (dict.ContainsKey("huellas_total"))
        {
            try { dict.Remove("huellas_por_dedo"); } catch { }
        }
        if (!dict.ContainsKey("documento") && dict.ContainsKey("dni")) dict["documento"] = dict["dni"];
        if (!dict.ContainsKey("nombres")) dict["nombres"] = "";
        if (!dict.ContainsKey("apellidos")) dict["apellidos"] = "";
        dict["sync_estado"] = "synced";
        return dict;
    }

    private static bool TieneEvidencia(Dictionary<string, object?> postulante)
    {
        bool tieneHuellas = int.TryParse(postulante.GetValueOrDefault("huellas_total")?.ToString(), out var total) && total > 0;
        bool tieneFoto = postulante.GetValueOrDefault("tiene_foto") is bool value && value;
        return tieneHuellas || tieneFoto;
    }

    private void TxtBuscar_TextChanged(object sender, TextChangedEventArgs e) => AplicarFiltro();

    private void AplicarFiltro()
    {
        string q = (TxtBuscar?.Text ?? "").Trim().ToLowerInvariant();
        _filtrada = string.IsNullOrWhiteSpace(q) ? _todos.ToList() : System.Linq.Enumerable.Where(_todos, d =>
            (d.GetValueOrDefault("documento")?.ToString() ?? "").ToLowerInvariant().Contains(q) ||
            (d.GetValueOrDefault("nombres")?.ToString() ?? "").ToLowerInvariant().Contains(q) ||
            (d.GetValueOrDefault("apellidos")?.ToString() ?? "").ToLowerInvariant().Contains(q)).ToList();
        _page = 0;
        RenderPage();
    }

    private void RenderPage()
    {
        var totalPages = Math.Max(1, (int)Math.Ceiling(_filtrada.Count / (double)PageSize));
        _page = Math.Min(Math.Max(0, _page), totalPages - 1);
        var page = _filtrada.Skip(_page * PageSize).Take(PageSize).ToList();
        DgPostulantes.Visibility = _filtrada.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = _filtrada.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DgPostulantes.ItemsSource = page;
        TxtCount.Text = $"{_filtrada.Count} postulante(s)";
        TxtPage.Text = $"{_page + 1}/{totalPages}";
        TxtPageInfo.Text = $"Página {_page + 1} de {totalPages} — {page.Count} en vista";
        BtnPrev.IsEnabled = _page > 0;
        BtnNext.IsEnabled = _page < totalPages - 1;
    }

    private void BtnPrev_Click(object sender, RoutedEventArgs e) { if (_page > 0) { _page--; RenderPage(); } }
    private void BtnNext_Click(object sender, RoutedEventArgs e) { _page++; RenderPage(); }

    private System.Threading.CancellationTokenSource? _actualizarCts;
    private async void BtnActualizarDatos_Click(object sender, RoutedEventArgs e)
    {
        // Segundo clic cancela
        if (_actualizarCts != null) { try { _actualizarCts.Cancel(); } catch { } return; }
        _actualizarCts = new System.Threading.CancellationTokenSource();
        var token = _actualizarCts.Token;
        BtnActualizarDatos.IsEnabled = true; BtnActualizarDatos.Content = "⏹ Detener";
        BtnActualizarDatos.ToolTip = "Clic de nuevo para detener";
        try
        {
            int ok = 0, fail = 0, hecho = 0;
            var todos = (_todos ?? new System.Collections.Generic.List<Dictionary<string, object?>>()).ToList();
            // Solo los que faltan: consulta previa, el loop ya no ve los demás
            var items = todos.Where(r => string.IsNullOrWhiteSpace(r.GetValueOrDefault("nombres")?.ToString())).ToList();
            int omitidos = todos.Count - items.Count;
            int total = items.Count;
            if (total == 0) { MessageBox.Show("Todos ya tienen datos, nada que actualizar.", "Actualizar datos", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            // Procesos una sola vez (antes se pedían por cada DNI)
            var pidsBase = new System.Collections.Generic.List<int>();
            if (_procesoId != 0) pidsBase.Add(_procesoId);
            try
            {
                var procJson = await _backend.GetProcesosAsync();
                var pdoc = System.Text.Json.JsonDocument.Parse(procJson).RootElement;
                System.Text.Json.JsonElement arr = default; bool has = false;
                if (pdoc.TryGetProperty("res", out var rr) && rr.ValueKind == System.Text.Json.JsonValueKind.Array) { arr = rr; has = true; }
                else if (pdoc.TryGetProperty("datos", out var dd) && dd.ValueKind == System.Text.Json.JsonValueKind.Array) { arr = dd; has = true; }
                if (has) foreach (var it in arr.EnumerateArray())
                {
                    int vv = 0;
                    if (it.TryGetProperty("id", out var ii) && ii.ValueKind == System.Text.Json.JsonValueKind.Number) vv = ii.GetInt32();
                    else if (it.TryGetProperty("value", out var v2) && v2.ValueKind == System.Text.Json.JsonValueKind.Number) vv = v2.GetInt32();
                    if (vv != 0 && !pidsBase.Contains(vv)) pidsBase.Add(vv);
                }
            } catch { }
            foreach (var row in items)
            {
                token.ThrowIfCancellationRequested();
                string dni = row.GetValueOrDefault("documento")?.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(dni)) continue;
                try
                {
                    string nom = "", ape = "";
                    foreach (var pidTry in pidsBase)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            var pj = await _backend.GetPostulantePagoAsync(dni, pidTry);
                            if (string.IsNullOrWhiteSpace(pj)) continue;
                            var doc = System.Text.Json.JsonDocument.Parse(pj).RootElement;
                            if (doc.ValueKind == System.Text.Json.JsonValueKind.Object && doc.TryGetProperty("status", out var st))
                            {
                                if (!st.GetBoolean()) continue;
                                if (doc.TryGetProperty("data", out var ddd)) doc = ddd;
                            }
                            if (doc.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                            if (doc.TryGetProperty("nombres", out var n)) nom = n.GetString() ?? "";
                            string pa = doc.TryGetProperty("primer_apellido", out var p1) ? p1.GetString() ?? "" : "";
                            string sa = doc.TryGetProperty("segundo_apellido", out var p2) ? p2.GetString() ?? "" : "";
                            ape = $"{pa} {sa}".Trim();
                            if (!string.IsNullOrWhiteSpace(nom)) break;
                        } catch { continue; }
                    }
                    if (string.IsNullOrWhiteSpace(nom)) { fail++; }
                    else
                    {
                        try
                        {
                            var pidPersona = await _backend.GetPersonaIdByDniAsync(dni);
                            if (pidPersona == null) { fail++; }
                            else
                            {
                                await _backend.UpdatePersonaAsync(pidPersona.Value, nom, ape, null);
                                row["nombres"] = nom; row["apellidos"] = ape;
                                try { await App.Sqlite.UpsertPostulanteAsync(dni, nom, ape, _procesoId, fromServer: true); } catch { }
                                ok++;
                            }
                        } catch { fail++; }
                    }
                } catch { fail++; }
                hecho++;
                if (hecho % 5 == 0 || hecho == total)
                    Dispatcher.Invoke(() => { TxtCount.Text = $"Actualizando {hecho}/{total} ({ok} actualizados)"; });
            }
            AplicarFiltro();
            MessageBox.Show(token.IsCancellationRequested ? $"Detenido: {ok} ok, {fail} fallidos, {omitidos} ya tenían datos" : $"Datos actualizados: {ok} ok, {fail} sin datos en inscripciones, {omitidos} ya tenían datos", "Actualizar datos", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException) { AplicarFiltro(); MessageBox.Show("Actualización detenida", "Actualizar datos", MessageBoxButton.OK, MessageBoxImage.Warning); }
        catch (Exception ex) { MessageBox.Show(ex.Message); }
        finally { _actualizarCts = null; BtnActualizarDatos.IsEnabled = true; BtnActualizarDatos.Content = "Actualizar datos"; BtnActualizarDatos.ToolTip = "Trae nombres desde inscripciones"; }
    }

    private async Task<(int ok, int omit, int fail)> SubirPendientesAsync()
    {
        try
        {
        try { await App.Sqlite.RepairOutboxAsync(); } catch { }
        var pend = await App.Sqlite.GetPendingOutboxAsync(200);
        int ok = 0, fail = 0, omit = 0;
        foreach (var it in pend)
        {
                string uuid = it["client_uuid"]?.ToString() ?? "";
                string dni = it["documento"]?.ToString() ?? "";
                int proc = 0; try { proc = Convert.ToInt32(it["proceso_id"] ?? 0); } catch { }
                string etapa = it["etapa"]?.ToString() ?? "Inscripción";
                string mano = it["mano"]?.ToString() ?? "derecha";
                string dedo = it["dedo"]?.ToString() ?? "indice";
                string path = it["imagen_path"]?.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(dni) || string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)) { await App.Sqlite.MarkOutboxAsync(uuid, "conflict", "sin archivo"); fail++; continue; }
                try
                {
                    var bytes = await Services.LocalCrypto.ReadDecryptedAsync(path);
                    bool bloquear = true, observar = true;
                    try
                    {
                        var cfg = System.Text.Json.JsonDocument.Parse(await _backend.GetTenantConfigAsync()).RootElement;
                        if (cfg.TryGetProperty("bloquear_inconsistentes", out var b)) bloquear = b.GetBoolean();
                        if (cfg.TryGetProperty("observar_inconsistentes", out var o)) observar = o.GetBoolean();
                    } catch { }
                    await _backend.SaveRegistroAsync(dni, proc, etapa, bytes, mano, dedo, 500, bloquear, observar);
                    await App.Sqlite.MarkOutboxAsync(uuid, "synced");
                    try { await App.Sqlite.MarkHuellaSyncedAsync(dni, proc, etapa, mano, dedo); } catch { }
                    ok++;
                }
                catch (Exception ex) when (ex.Message.Contains("409"))
                {
                    await App.Sqlite.MarkOutboxAsync(uuid, "conflict", ex.Message);
                    omit++;
                }
                catch (Exception ex) { await App.Sqlite.MarkOutboxAsync(uuid, "pending", ex.Message); fail++; }
            }
            return (ok, omit, fail);
        } catch (Exception ex) { throw new Exception("No se pudo completar la subida de pendientes: " + ex.Message, ex); }
    }

    private async void BtnSubir_Click(object sender, RoutedEventArgs e)
    {
        BtnSubir.IsEnabled = false; BtnSubir.Content = "Subiendo...";
        try
        {
            var (ok, omit, fail) = await SubirPendientesAsync();
            int rest = await App.Sqlite.CountPendingOutboxAsync();
            MessageBox.Show($"Subidos: {ok}, conflictos (409, revisar en Conflictos): {omit}, fallidos: {fail}\nPendientes restantes: {rest}", "Subir pendientes", MessageBoxButton.OK, MessageBoxImage.Information);
            await LoadDataAsync();
        } catch (Exception ex) { MessageBox.Show(ex.Message); }
        finally { BtnSubir.IsEnabled = true; BtnSubir.Content = "⬆ Subir pendientes"; }
    }

    private async void BtnGestionar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not Dictionary<string, object?> row) return;
        string dni = row.GetValueOrDefault("documento")?.ToString() ?? "";
        string nombres = row.GetValueOrDefault("nombres")?.ToString() ?? "";
        string apellidos = row.GetValueOrDefault("apellidos")?.ToString() ?? "";
        if (string.IsNullOrWhiteSpace(dni)) { MessageBox.Show("Sin DNI"); return; }
        var win = new GestionarPostulanteWindow(_backend, dni, nombres, apellidos, ActiveProcess.Required.Id);
        win.Owner = Window.GetWindow(this);
        win.ShowDialog();
        if (win.HuboCambios) await LoadDataAsync();
    }
}

public class GestionarPostulanteWindow : Window
{
    private readonly BackendService _backend;
    private readonly string _dni;
    private readonly string _nombres;
    private readonly string _apellidos;
    private readonly int _procesoId;
    private DataGrid _grid = null!;
    private TextBlock _info = null!;
    private System.Windows.Controls.Image _imgFoto = null!;
    public bool HuboCambios { get; private set; }
    public GestionarPostulanteWindow(BackendService backend, string dni, string nombres, string apellidos, int procesoId)
    {
        _backend = backend; _dni = dni; _nombres = nombres; _apellidos = apellidos; _procesoId = procesoId;
        Title = $"Gestión postulante {dni} - {nombres} {apellidos}".Trim();
        Width = 1120; Height = 680; MinWidth = 1000; MinHeight = 600; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (System.Windows.Media.Brush)(System.Windows.Application.Current.TryFindResource("BgMainBrush") ?? System.Windows.Media.Brushes.White);
        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        // Cabecera datos + foto
        var top = new Grid { Margin = new Thickness(0,0,0,12) };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var header = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(new TextBlock { Text = $"DNI: {dni}", FontWeight = FontWeights.Bold, FontSize=14 });
        header.Children.Add(new TextBlock { Text = $"{nombres} {apellidos}", FontSize=13, Foreground = System.Windows.Media.Brushes.Gray });
        header.Children.Add(new TextBlock { Text = "Click en foto para ampliar • huellas abajo son por proceso/etapa", FontSize=11, Foreground = System.Windows.Media.Brushes.Gray, Margin=new Thickness(0,4,0,0) });
        var headerBtns = new StackPanel { Orientation = Orientation.Horizontal, Margin=new Thickness(0,8,0,0) };
        var btnRec = new Button { Content = "Recargar", Padding = new Thickness(10,4,10,4) };
        btnRec.Click += async (_,_) => await CargarAsync(); headerBtns.Children.Add(btnRec);
        var btnJson = new Button { Content = "Ver JSON", Padding = new Thickness(10,4,10,4), Margin = new Thickness(8,0,0,0) };
        btnJson.Click += async (_,_) => await VerJsonAsync(); headerBtns.Children.Add(btnJson);
        header.Children.Add(headerBtns);
        Grid.SetColumn(header,0); top.Children.Add(header);
        var fotoBorder = new Border { Width=220, Height=260, CornerRadius=new CornerRadius(12), Background=new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF1,0xF5,0xF9)), ClipToBounds=true, Margin=new Thickness(12,0,0,0), Cursor=System.Windows.Input.Cursors.Hand };
        _imgFoto = new System.Windows.Controls.Image { Stretch = System.Windows.Media.Stretch.Uniform };
        fotoBorder.Child = _imgFoto;
        fotoBorder.MouseLeftButtonUp += async (_,_) => await VerFotoGrandeAsync();
        Grid.SetColumn(fotoBorder,1); top.Children.Add(fotoBorder);
        Grid.SetRow(top,0); root.Children.Add(top);
        var subHeader = new TextBlock { Text="Huellas registradas", FontWeight=FontWeights.SemiBold, Margin=new Thickness(0,0,0,6) };
        Grid.SetRow(subHeader,1); root.Children.Add(subHeader);
        _grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, HeadersVisibility = DataGridHeadersVisibility.Column };
        _grid.Columns.Add(new DataGridTextColumn { Header="ID", Binding = new System.Windows.Data.Binding("[id]"), Width=60 });
        _grid.Columns.Add(new DataGridTextColumn { Header="Mano", Binding = new System.Windows.Data.Binding("[mano]"), Width=100 });
        _grid.Columns.Add(new DataGridTextColumn { Header="Dedo", Binding = new System.Windows.Data.Binding("[dedo]"), Width=100 });
        _grid.Columns.Add(new DataGridTextColumn { Header="Proceso", Binding = new System.Windows.Data.Binding("[proceso_nombre]"), Width=220 });
        _grid.Columns.Add(new DataGridTextColumn { Header="Etapa", Binding = new System.Windows.Data.Binding("[etapa]"), Width=130 });
        _grid.Columns.Add(new DataGridTextColumn { Header="Estado", Binding = new System.Windows.Data.Binding("[estado_consistencia]"), Width=120 });
        _grid.Columns.Add(new DataGridTextColumn { Header="Sync", Binding = new System.Windows.Data.Binding("[sync_estado]"), Width=90 });
        _grid.Columns.Add(new DataGridTextColumn { Header="Fecha", Binding = new System.Windows.Data.Binding("[fecha_registro]"), Width=150 });
        _grid.Columns.Add(new DataGridTextColumn { Header="Operador", Binding = new System.Windows.Data.Binding("[operador]"), Width=180 });
        var colAcc = new DataGridTemplateColumn { Header="Acciones", Width=240 };
        var tpl = new System.Windows.DataTemplate();
        var spFactory = new FrameworkElementFactory(typeof(StackPanel)); spFactory.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        var btnVer = new FrameworkElementFactory(typeof(Button)); btnVer.SetValue(Button.ContentProperty, "Ver"); btnVer.SetValue(Button.MarginProperty, new Thickness(0,0,4,0)); btnVer.SetValue(Button.PaddingProperty, new Thickness(6,2,6,2)); btnVer.AddHandler(Button.ClickEvent, new RoutedEventHandler(async (s,ev) => { if (((Button)s).Tag is Dictionary<string,object?> r) await VerAsync(r); }));
        btnVer.SetBinding(Button.TagProperty, new System.Windows.Data.Binding()); spFactory.AppendChild(btnVer);
        var btnObs = new FrameworkElementFactory(typeof(Button)); btnObs.SetValue(Button.ContentProperty, "Observar"); btnObs.SetValue(Button.MarginProperty, new Thickness(0,0,4,0)); btnObs.SetValue(Button.PaddingProperty, new Thickness(6,2,6,2)); btnObs.AddHandler(Button.ClickEvent, new RoutedEventHandler(async (s,ev) => { if (((Button)s).Tag is Dictionary<string,object?> r) await ObservarAsync(r); }));
        btnObs.SetBinding(Button.TagProperty, new System.Windows.Data.Binding()); spFactory.AppendChild(btnObs);
        var btnDel = new FrameworkElementFactory(typeof(Button)); btnDel.SetValue(Button.ContentProperty, "Eliminar"); btnDel.SetValue(Button.PaddingProperty, new Thickness(6,2,6,2)); btnDel.AddHandler(Button.ClickEvent, new RoutedEventHandler(async (s,ev) => { if (((Button)s).Tag is Dictionary<string,object?> r) await EliminarAsync(r); }));
        btnDel.SetBinding(Button.TagProperty, new System.Windows.Data.Binding()); spFactory.AppendChild(btnDel);
        var enrollmentActionStyle = new Style(typeof(Button));
        var examCapture = new DataTrigger { Binding = new System.Windows.Data.Binding("[es_captura_examen]"), Value = true };
        examCapture.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        enrollmentActionStyle.Triggers.Add(examCapture);
        btnObs.SetValue(StyleProperty, enrollmentActionStyle);
        btnDel.SetValue(StyleProperty, enrollmentActionStyle);
        tpl.VisualTree = spFactory; colAcc.CellTemplate = tpl; _grid.Columns.Add(colAcc);
        Grid.SetRow(_grid,2); root.Children.Add(_grid);
        _info = new TextBlock { Margin = new Thickness(0,8,0,0), Foreground = System.Windows.Media.Brushes.Gray, FontSize=11 };
        Grid.SetRow(_info,3); root.Children.Add(_info);
        PreviewKeyDown += (s,e) => { if (e.Key == System.Windows.Input.Key.Escape) Close(); }; Content = root;
        Loaded += async (_,_) => await CargarAsync();
    }
    private byte[]? _fotoBytesCache;
    private async Task CargarAsync()
    {
        try
        {
            // foto - intenta backend, si offline usa local
            try { var fb = await _backend.GetFotoAsync(_dni, _procesoId); _fotoBytesCache = fb; if (fb!=null && fb.Length>0){ var bmp=new System.Windows.Media.Imaging.BitmapImage(); bmp.BeginInit(); bmp.StreamSource=new System.IO.MemoryStream(fb); bmp.CacheOption=System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bmp.EndInit(); bmp.Freeze(); _imgFoto.Source=bmp; } else _imgFoto.Source=null; } catch { _imgFoto.Source=null; }
            var json = await _backend.GetRegistrosAsync(_dni);
            var doc = System.Text.Json.JsonDocument.Parse(json);
            var data = doc.RootElement.GetProperty("data");
            var list = new System.Collections.Generic.List<Dictionary<string,object?>>();
            foreach (var r in data.EnumerateArray())
            {
                var d = new Dictionary<string,object?>();
                foreach (var p in r.EnumerateObject()) d[p.Name] = p.Value.ValueKind==System.Text.Json.JsonValueKind.Number? (p.Value.TryGetInt32(out var iv)? iv : p.Value.GetDouble()) : p.Value.ValueKind==System.Text.Json.JsonValueKind.String? p.Value.GetString() : p.Value.ToString();
                d["sync_estado"] = "synced";
                d["operador"] = "";
                list.Add(d);
            }
            _grid.ItemsSource = list;
            _info.Text = $"{list.Count} huella(s) • {_nombres} {_apellidos}";
            try
            {
                var captures = await _backend.ExamGetAsync($"postulantes/{Uri.EscapeDataString(_dni)}/capturas");
                foreach (var capture in captures.GetProperty("data").EnumerateArray())
                {
                    bool verified = capture.GetProperty("condicion").GetString() == "verificada";
                    list.Add(new Dictionary<string, object?>
                    {
                        ["id"] = capture.GetProperty("id").GetInt32(),
                        ["control_id"] = capture.GetProperty("control_id").GetString(),
                        ["es_captura_examen"] = true,
                        ["mano"] = capture.GetProperty("mano").GetString(),
                        ["dedo"] = capture.GetProperty("dedo").GetString(),
                        ["proceso_nombre"] = capture.GetProperty("proceso_nombre").GetString(),
                        ["etapa"] = "Examen",
                        ["operador"] = capture.TryGetProperty("operador", out var operatorName) ? operatorName.GetString() : "",
                        ["estado_consistencia"] = verified ? "Verificada" : "Validación manual",
                        ["sync_estado"] = "synced",
                        ["fecha_registro"] = capture.GetProperty("fecha").GetString()
                    });
                }
                _grid.Items.Refresh();
                _info.Text = $"{list.Count} huella(s) • {_nombres} {_apellidos}";
            }
            catch (Exception ex)
            {
                _info.Text += $" • Error al consultar capturas del examen: {ex.Message}";
            }
        } catch (Exception ex)
        {
            bool offline = ex.Message.Contains("127.0.0.1:8080") || ex.Message.Contains("denegó");
            if (offline)
            {
                try
                {
                    // fallback SQLite local
                    var local = await App.Sqlite.GetHuellasAsync(_dni, "", "");
                    // GetHuellasAsync filtra por mano/dedo, necesitamos todas para este DNI -> query directa
                    var all = await App.Sqlite.GetAllHuellasAsync();
                    var filtered = System.Linq.Enumerable.Where(all, h => h["documento"]?.ToString()==_dni);
                    var list2 = new System.Collections.Generic.List<Dictionary<string,object?>>();
                    foreach (var h in filtered)
                    {
                        int pidLoc = 0; try { pidLoc = Convert.ToInt32(h["proceso_id"] ?? 0); } catch { }
                        string nomLoc = "—"; try { nomLoc = await App.Sqlite.GetNombreProcesoLocalAsync(pidLoc); } catch { }
                        list2.Add(new Dictionary<string,object?>{ ["id"]=h["id"], ["mano"]=h["mano"], ["dedo"]=h["dedo"], ["id_proceso"]=h["proceso_id"], ["proceso_nombre"]=nomLoc, ["etapa"]=h["etapa"], ["estado_consistencia"]=h["estado"]??"pendiente_sync", ["sync_estado"]="pendiente", ["fecha_registro"]=h["firma"]?.ToString()?.Substring(0,8)??"" });
                    }
                    _grid.ItemsSource = list2;
                    _info.Text = $"{list2.Count} huella(s) local (offline) • {_nombres} {_apellidos}";
                    // intentar foto local
                    try { var dir = Services.DesktopStorage.FingerprintCache; var files = System.IO.Directory.GetFiles(dir, $"offline_{_dni}_*.png"); if (files.Length>0) { var fb2 = await Services.LocalCrypto.ReadDecryptedAsync(files[0]); var bmp2=new System.Windows.Media.Imaging.BitmapImage(); bmp2.BeginInit(); bmp2.StreamSource=new System.IO.MemoryStream(fb2); bmp2.CacheOption=System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bmp2.EndInit(); bmp2.Freeze(); _imgFoto.Source=bmp2; _fotoBytesCache=fb2; } } catch {}
                    return;
                } catch (Exception ex2) { _info.Text = $"Offline sin datos: {ex2.Message}"; }
            }
            _info.Text = ex.Message;
        }
    }
    private async Task VerFotoGrandeAsync()
    {
        if (_fotoBytesCache==null || _fotoBytesCache.Length==0){ MessageBox.Show("Sin foto"); return; }
        var w=new Window{Title=$"Foto {_dni}", Width=540, Height=600, WindowStartupLocation=WindowStartupLocation.CenterOwner, Owner=this, Background=(System.Windows.Media.Brush)(System.Windows.Application.Current.TryFindResource("BgMainBrush") ?? System.Windows.Media.Brushes.White)};
        var bmp=new System.Windows.Media.Imaging.BitmapImage(); bmp.BeginInit(); bmp.StreamSource=new System.IO.MemoryStream(_fotoBytesCache); bmp.CacheOption=System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bmp.EndInit(); bmp.Freeze();
        w.Content=new System.Windows.Controls.Image{ Source=bmp, Stretch=System.Windows.Media.Stretch.Uniform, Margin=new Thickness(12)}; w.PreviewKeyDown+=(s,ev)=>{if(ev.Key==System.Windows.Input.Key.Escape) w.Close();}; w.ShowDialog();
    }
    private void MostrarHuella(byte[] img, string titulo, bool examCapture = false)
    {
        var w = new Window { Title = titulo, Width = 400, Height = 560, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this };
        var bmp = new System.Windows.Media.Imaging.BitmapImage(); bmp.BeginInit(); bmp.StreamSource = new System.IO.MemoryStream(img); bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bmp.EndInit(); bmp.Freeze();
        var root = new StackPanel { Margin = new Thickness(12) };
        root.Children.Add(new System.Windows.Controls.Image { Source = examCapture ? FingerprintPreview.ForExamCapture(bmp) : bmp, Stretch = System.Windows.Media.Stretch.Uniform, Height = 440 });
        var btnDown = new Button { Content = "Descargar PNG", Padding = new Thickness(14,6,14,6), Margin = new Thickness(0,10,0,0), HorizontalAlignment = HorizontalAlignment.Right };
        btnDown.Click += (_,__) =>
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { FileName = titulo.Replace(" ", "_") + ".png", Filter = "PNG (*.png)|*.png" };
            if (dlg.ShowDialog() == true)
            {
                try
                {
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                    using var stream = System.IO.File.Create(dlg.FileName);
                    encoder.Save(stream);
                }
                catch (Exception ex) { MessageBox.Show(ex.Message); }
            }
        };
        root.Children.Add(btnDown);
        w.Content = root;
        w.PreviewKeyDown += (s,ev) => { if (ev.Key == System.Windows.Input.Key.Escape) w.Close(); };
        w.Show();
    }
    private async Task VerAsync(Dictionary<string,object?> row)
    {
        if (row.GetValueOrDefault("control_id") is string controlId)
        {
            try
            {
                var capture = await _backend.ExamGetAsync($"postulantes/{Uri.EscapeDataString(_dni)}/capturas/{Uri.EscapeDataString(controlId)}");
                MostrarHuella(capture.GetProperty("captura_b64").GetBytesFromBase64(), $"Huella examen {row["id"]}", examCapture: true);
            }
            catch (Exception ex) { MessageBox.Show(ex.Message); }
            return;
        }

        int id = Convert.ToInt32(row["id"]);
        try
        {
            var img = await _backend.GetHuellaImagenAsync(id);
            if (img==null) throw new Exception("Sin imagen backend");
            MostrarHuella(img, $"Huella {id}");
            return;
        } catch {}
        // offline fallback: buscar en SQLite png_cache
        try
        {
            var all = await App.Sqlite.GetAllHuellasAsync();
            var found = System.Linq.Enumerable.FirstOrDefault(all, h=> Convert.ToInt32(h["id"])==id);
            string path = found?["imagen_path"]?.ToString() ?? "";
            if (!string.IsNullOrWhiteSpace(path) && System.IO.File.Exists(path))
            {
                var bytes = await Services.LocalCrypto.ReadDecryptedAsync(path);
                MostrarHuella(bytes, $"Huella {id} (offline)");
                return;
            }
            MessageBox.Show("Sin imagen (offline y sin cache)");
        } catch (Exception ex){ MessageBox.Show(ex.Message); }
    }
    private async Task ObservarAsync(Dictionary<string,object?> row)
    {
        int id = Convert.ToInt32(row["id"]);
        string estado = row.GetValueOrDefault("estado_consistencia")?.ToString() ?? "";
        if (estado == "observado") { MessageBox.Show("Ya está observada — revisa en Observadas para Aprobar/Rechazar"); return; }
        if (MessageBox.Show($"¿Marcar huella {id} como observada? Aparecerá en Observadas para revisión.", "Observar", MessageBoxButton.YesNo, MessageBoxImage.Question)!=MessageBoxResult.Yes) return;
        try
        {
            var persona = await _backend.GetPersonaIdByDniAsync(_dni);
            if (persona==null) { MessageBox.Show("Persona no encontrada"); return; }
            await _backend.ObservarPersonaAsync(persona.Value, $"observar huella {id} de {_dni}");
            HuboCambios = true;
            await CargarAsync();
            MessageBox.Show("Marcada como observada — revisa en 👁 Observadas (solo admin)");
        } catch (Exception ex){ MessageBox.Show($"No se pudo observar: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error); }
    }
    private async Task VerJsonAsync()
    {
        try
        {
            var pid = await _backend.GetPersonaIdByDniAsync(_dni);
            if (pid == null) { MessageBox.Show("Persona no encontrada en backend"); return; }
            var json = await _backend.GetPersonaDetalleAsync(pid.Value);
            var doc = System.Text.Json.JsonDocument.Parse(json).RootElement;
            string meta = doc.TryGetProperty("metadatos", out var m) ? m.GetRawText() : "{}";
            string pretty = System.Text.Json.JsonSerializer.Serialize(System.Text.Json.JsonDocument.Parse(meta).RootElement, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            var w = new Window { Title = $"JSON {_dni}", Width = 560, Height = 520, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this };
            var root = new StackPanel { Margin = new Thickness(16) };
            root.Children.Add(new TextBlock { Text = $"DNI {_dni} • persona {pid}", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,0,0,8) });
            var txt = new TextBox { Text = pretty, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 11, Height = 360, TextWrapping = TextWrapping.NoWrap };
            root.Children.Add(txt);
            var row2 = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,12,0,0) };
            var bOk = new Button { Content = "Guardar JSON", Padding = new Thickness(14,6,14,6), Margin = new Thickness(0,0,8,0) };
            var bNo = new Button { Content = "Cerrar", Padding = new Thickness(14,6,14,6) };
            bNo.Click += (_,__) => w.Close();
            bOk.Click += async (_,__) => { try { await _backend.UpdatePersonaAsync(pid.Value, null, null, txt.Text); MessageBox.Show("JSON guardado"); w.Close(); } catch (Exception ex) { MessageBox.Show("JSON inválido o error: " + ex.Message); } };
            row2.Children.Add(bOk); row2.Children.Add(bNo); root.Children.Add(row2);
            w.Content = root;
            w.PreviewKeyDown += (s,ev) => { if (ev.Key == System.Windows.Input.Key.Escape) w.Close(); };
            w.ShowDialog();
        } catch (Exception ex) { MessageBox.Show(ex.Message); }
    }
    private async Task EliminarAsync(Dictionary<string,object?> row)
    {
        int id = Convert.ToInt32(row["id"]);
        if (MessageBox.Show($"¿Eliminar huella {id}?", "Eliminar", MessageBoxButton.YesNo, MessageBoxImage.Warning)!=MessageBoxResult.Yes) return;
        try { await _backend.DeleteHuellaAsync(id); HuboCambios = true; await CargarAsync(); return; } catch (Exception ex) when (ex.Message.Contains("127.0.0.1:8080") || ex.Message.Contains("denegó"))
        {
            try { await App.Sqlite.DeleteLocalHuellaAsync(id); HuboCambios = true; await CargarAsync(); MessageBox.Show("Eliminada local (offline, se sincronizará)"); return; } catch (Exception ex2){ MessageBox.Show(ex2.Message); return; }
        }
        catch (Exception ex){ MessageBox.Show(ex.Message); }
    }
}
