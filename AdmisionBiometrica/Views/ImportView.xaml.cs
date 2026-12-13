using System;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace AdmisionBiometrica.Views;

public partial class ImportView : UserControl
{
    private readonly BackendService _backend;
    private readonly System.Collections.Generic.List<string> _detalleFull = new();
    private System.Threading.CancellationTokenSource? _localCts;
    private volatile bool _localPaused;
    private string? _serverTaskId;
    private volatile bool _serverPaused;

    public ImportView(BackendService backend)
    {
        InitializeComponent();
        _backend = backend;
        Loaded += async (_, _) => await CargarProcesosAsync();
    }

    private Task CargarProcesosAsync()
    {
        var process = ActiveProcess.Required;
        CmbProcesoImport.Items.Clear();
        CmbProcesoImport.Items.Add(new ComboBoxItem { Content = process.Name, Tag = process.Id });
        CmbProcesoImport.SelectedIndex = 0;
        return Task.CompletedTask;
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Seleccionar carpeta de huellas" };
        if (dialog.ShowDialog() == true)
            TxtFolderPath.Text = dialog.FolderName;
    }

    private async void BtnImportLocal_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(TxtFolderPath.Text)) { MessageBox.Show("Seleccione una carpeta primero."); return; }
        BtnImportLocal.IsEnabled = false; BtnPausarLocal.IsEnabled = true; BtnDetenerLocal.IsEnabled = true;
        try
        {
            int? procesoId = null;
            if (CmbProcesoImport.SelectedItem is ComboBoxItem sel && sel.Tag is int v && v != 0) procesoId = v;
            string dedo = "indice";
            if (CmbDedoImport.SelectedItem is ComboBoxItem dSel && dSel.Content is string ds) dedo = ds.ToLowerInvariant().Replace("í", "i");
            string etapa = "Inscripción";
            if (CmbEtapaImport.SelectedItem is ComboBoxItem eSel && eSel.Content is string es) etapa = es;
            bool omitirExistentes = ChkOmitirExistentes.IsChecked != false;
            var (derechos, izquierdos) = FingerprintImportFiles.Read(TxtFolderPath.Text);
            var dnis = derechos.Keys.Concat(izquierdos.Keys).Distinct().ToList();
            int ok = 0;
            int hecho = 0;
            _detalleFull.Clear();
            _localCts = new System.Threading.CancellationTokenSource();
            _localPaused = false;
            BtnPausarLocal.Content = "⏸";
            ProgressPanel.Visibility = Visibility.Visible;
            ResultPanel.Visibility = Visibility.Collapsed;
            ProgressStatus.Text = $"Importando {dnis.Count} a local...";
            int workersLoc = 4;
            if (CmbWorkers.SelectedItem is ComboBoxItem wSel && int.TryParse(wSel.Content?.ToString(), out var wv)) workersLoc = wv;
            workersLoc = Math.Min(Math.Max(1, workersLoc), Math.Max(2, Math.Min(4, Environment.ProcessorCount)));
            using var semLoc = new SemaphoreSlim(workersLoc);
            using var dbLock = new SemaphoreSlim(1, 1);
            var tokenLoc = _localCts.Token;
            var jobsLoc = dnis.Select(async dni =>
            {
                await semLoc.WaitAsync(tokenLoc);
                try
                {
                    tokenLoc.ThrowIfCancellationRequested();
                    while (_localPaused) await Task.Delay(200, tokenLoc);
                    foreach (var (path, mano) in new[] { (derechos.TryGetValue(dni, out var dp) ? dp : null, "derecha"), (izquierdos.TryGetValue(dni, out var ip) ? ip : null, "izquierda") })
                    {
                        if (path == null) continue;
                        tokenLoc.ThrowIfCancellationRequested();
                        while (_localPaused) await Task.Delay(200, tokenLoc);
                        try
                        {
                            if (omitirExistentes)
                            {
                                bool ya;
                                await dbLock.WaitAsync(tokenLoc);
                                try { ya = await App.Sqlite.HasHuellaAsync(dni, procesoId ?? 0, etapa, mano, dedo); }
                                finally { dbLock.Release(); }
                                if (ya)
                                {
                                    lock (_detalleFull) _detalleFull.Add($"↷ {dni} {mano}: omitido (ya importada)");
                                    continue;
                                }
                            }
                            var bytes = await System.IO.File.ReadAllBytesAsync(path, tokenLoc);
                            var tpl = await Task.Run(() => Services.LocalMatcherService.Extract(bytes), tokenLoc);
                            var b64 = Services.LocalMatcherService.ToBase64(tpl);
                            var firma = Services.LocalMatcherService.ComputeFirma(b64);
                            var dir = Services.DesktopStorage.FingerprintCache;
                            System.IO.Directory.CreateDirectory(dir);
                            var pp = System.IO.Path.Combine(dir, $"local_{dni}_{(mano == "derecha" ? "der" : "izq")}_{Guid.NewGuid():N}.png");
                            await Services.LocalCrypto.WriteEncryptedAsync(pp, bytes);
                            await dbLock.WaitAsync(tokenLoc);
                            try
                            {
                                await App.Sqlite.UpsertPostulanteAsync(dni, "", "", procesoId ?? 0);
                                await App.Sqlite.AddHuellaAsync(dni, procesoId ?? 0, etapa, mano, dedo, "pendiente_sync", pp, b64, firma);
                                await App.Sqlite.AddOutboxAsync(Guid.NewGuid().ToString(), dni, procesoId ?? 0, etapa, mano, dedo, pp);
                            }
                            finally { dbLock.Release(); }
                            lock (_detalleFull) _detalleFull.Add($"✓ {dni} {mano}: local pendiente");
                            System.Threading.Interlocked.Increment(ref ok);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { lock (_detalleFull) _detalleFull.Add($"✗ {dni} {mano}: {ex.Message}"); }
                    }
                    int h = System.Threading.Interlocked.Increment(ref hecho);
                    if (h % 5 == 0 || h == dnis.Count)
                    {
                        int pct = dnis.Count > 0 ? (int)(h * 100.0 / dnis.Count) : 100;
                        await Dispatcher.InvokeAsync(() =>
                        {
                            ProgressBar.Value = pct; ProgressPercent.Text = $"{pct}%";
                            ProgressDetail.Text = $"{h}/{dnis.Count} DNIs";
                            LstDetalle.ItemsSource = _detalleFull.ToList();
                            TxtBadge.Text = $"{_detalleFull.Count} huellas";
                        });
                    }
                }
                finally { semLoc.Release(); }
            });
            try { await Task.WhenAll(jobsLoc); }
            catch (OperationCanceledException) { ProgressDetail.Text = "Detenido por el usuario"; }
            ProgressPanel.Visibility = Visibility.Visible;
            ProgressBar.Value = 100; ProgressPercent.Text = "100%";
            ProgressDetail.Text = $"{ok} huellas a local (pendiente subir)";
            ResultPanel.Visibility = Visibility.Visible;
            ResultText.Text = "Importación local completa";
            ResultDetail.Text = $"Usa Postulantes → Sincronizar/Subir pendientes con servidor encendido";
        } catch (Exception ex) { MessageBox.Show(ex.Message); }
        finally { BtnImportLocal.IsEnabled = true; BtnPausarLocal.IsEnabled = false; BtnDetenerLocal.IsEnabled = false; }
    }

    private void BtnPausarLocal_Click(object sender, RoutedEventArgs e)
    {
        _localPaused = !_localPaused;
        BtnPausarLocal.Content = _localPaused ? "▶" : "⏸";
    }

    private void BtnDetenerLocal_Click(object sender, RoutedEventArgs e)
    {
        try { _localCts?.Cancel(); } catch { }
    }

    private async void BtnImport_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(TxtFolderPath.Text))
        {
            MessageBox.Show("Seleccione una carpeta primero.", "Importar",
                            MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        BtnImport.IsEnabled = false; BtnPausar.IsEnabled = true; BtnDetener.IsEnabled = true;
        _serverPaused = false; BtnPausar.Content = "⏸";
        ProgressPanel.Visibility = Visibility.Visible;
        ResultPanel.Visibility = Visibility.Collapsed;
        ProgressBar.Value = 0;
        ProgressPercent.Text = "0%";
        ProgressStatus.Text = "Iniciando...";
        _detalleFull.Clear();

        // Validar permisos admin
        if (App.UserRol != 1)
        {
            MessageBox.Show("Solo administradores pueden importar", "Permiso", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        int? procesoId = null;
        if (CmbProcesoImport.SelectedItem is ComboBoxItem sel && sel.Tag is int v && v != 0) procesoId = v;
        string dedo = "indice";
        if (CmbDedoImport.SelectedItem is ComboBoxItem dSel && dSel.Content is string ds) dedo = ds.ToLowerInvariant().Replace("í", "i");
        string etapa = "Inscripción";
        if (CmbEtapaImport.SelectedItem is ComboBoxItem eSel && eSel.Content is string es) etapa = es;
        bool bloquear = ChkBloquearImport.IsChecked == true;
        bool observar = ChkObservarImport.IsChecked == true;
        bool omitirExistentes = ChkOmitirExistentes.IsChecked != false;
        int workers = 4;
        if (CmbWorkers.SelectedItem is ComboBoxItem wSel && int.TryParse(wSel.Content?.ToString(), out var w)) workers = w;

        try
        {
            await _backend.EnsureExamSessionAsync();
            var result = await _backend.ImportFolderAsync(TxtFolderPath.Text, procesoId, dedo, 500, etapa, bloquear, observar, workers, omitirExistentes);
            var json = JsonDocument.Parse(result).RootElement;
            var taskId = json.GetProperty("task_id").GetString();
            _serverTaskId = taskId;
            var total = json.GetProperty("total").GetInt32();

            ProgressStatus.Text = $"Importando {total} postulantes...";

            int sinAvance = 0, ultimoProcesados = -1;
            while (true)
            {
                await Task.Delay(2000);

                string statusJson;
                try { statusJson = await _backend.GetImportStatusAsync(taskId!); }
                catch (Exception ex)
                {
                    ProgressDetail.Text = $"Error de estado: {ex.Message}";
                    if (++sinAvance > 5) throw;
                    continue;
                }
                var status = JsonDocument.Parse(statusJson).RootElement;

                var statusStr = status.GetProperty("status").GetString();
                var procesados = status.GetProperty("procesados").GetInt32();
                var errores = status.GetProperty("errores").GetInt32();
                int subidas = status.GetProperty("subidas").GetInt32();
                int omitidas = status.GetProperty("omitidas").GetInt32();
                int fallidas = status.GetProperty("fallidas").GetInt32();
                int totalHuellas = status.GetProperty("total_huellas").GetInt32();
                string fatal = status.TryGetProperty("error_fatal", out var fatalValue) ? fatalValue.GetString() ?? "" : "";

                var percent = total > 0 ? (int)(procesados * 100.0 / total) : 0;
                ProgressBar.Value = percent;
                ProgressPercent.Text = $"{percent}%";
                ProgressDetail.Text = $"{procesados}/{total} DNIs · {subidas}/{totalHuellas} huellas subidas · {omitidas} ya existentes · {fallidas} fallidas";
                if (status.TryGetProperty("detalles", out var det) && det.ValueKind == JsonValueKind.Array)
                {
                    _detalleFull.Clear();
                    foreach (var d in det.EnumerateArray())
                    {
                        string dni = d.TryGetProperty("dni", out var dd) ? dd.GetString() ?? "" : "";
                        string mano = d.TryGetProperty("mano", out var mm) ? mm.GetString() ?? "" : "";
                        string est = d.TryGetProperty("estado", out var ee) ? ee.GetString() ?? "" : "";
                        string msg = d.TryGetProperty("detalle", out var mg) ? mg.GetString() ?? "" : "";
                        _detalleFull.Add($"{(est == "ok" ? "✓" : "✗")} {dni} {mano}: {est} {msg}");
                    }
                    LstDetalle.ItemsSource = _detalleFull.ToList();
                    TxtBadge.Text = $"{subidas} subidas · {omitidas} existentes · {fallidas} fallidas";
                }

                if (procesados == ultimoProcesados) sinAvance++; else { sinAvance = 0; ultimoProcesados = procesados; }
                if (statusStr == "completed" || statusStr == "cancelled")
                {
                    bool complete = statusStr == "completed" && errores == 0 && fallidas == 0 && fatal.Length == 0
                        && subidas + omitidas == totalHuellas;
                    ResultPanel.Visibility = Visibility.Visible;
                    ResultIcon.Text = complete ? "✓" : "!";
                    ResultIcon.Foreground = complete ? Brushes.ForestGreen : Brushes.DarkOrange;
                    ResultText.Text = complete ? "Importación completa" : statusStr == "cancelled" ? "Importación detenida" : "Importación incompleta: revise los errores";
                    ResultDetail.Text = $"Origen: {totalHuellas} huellas. Subidas: {subidas}. Existentes: {omitidas}. Fallidas: {fallidas}. Pendientes: {Math.Max(0, totalHuellas - subidas - omitidas - fallidas)}. {fatal}";
                    break;
                }
                if (sinAvance > 30)
                {
                    ProgressDetail.Text += " · esperando disponibilidad del servidor; el lote continúa activo";
                }
            }
        }
        catch (Exception ex)
        {
            ResultPanel.Visibility = Visibility.Visible;
            ResultIcon.Text = "✗";
            ResultIcon.Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
            ResultText.Text = "Error en la importación";
            ResultDetail.Text = ex.Message;
        }
        finally
        {
            BtnImport.IsEnabled = true; BtnPausar.IsEnabled = false; BtnDetener.IsEnabled = false;
            _serverTaskId = null;
        }
    }

    private void BtnPausar_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_serverTaskId)) return;
        _serverPaused = !_serverPaused;
        _backend.PauseImportTask(_serverTaskId, _serverPaused);
        BtnPausar.Content = _serverPaused ? "▶" : "⏸";
    }

    private void BtnDetener_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_serverTaskId)) return;
        _backend.CancelImportTask(_serverTaskId);
    }

    private void RenderDetallePage()
    {
        LstDetalle.ItemsSource = _detalleFull.ToList();
        TxtBadge.Text = $"{_detalleFull.Count} huellas";
    }
}
