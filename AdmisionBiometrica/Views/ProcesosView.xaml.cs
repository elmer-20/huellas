using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace AdmisionBiometrica.Views;

public partial class ProcesosView : UserControl
{
    private readonly BackendService _backend;
    private int _offset = 0;
    private int _limit = 25;
    private int _totalCache = 0;

    public ProcesosView(BackendService backend)
    {
        InitializeComponent();
        _backend = backend;
        Loaded += async (_, _) => await CargarAsync();
    }

    private async Task CargarAsync()
    {
        try
        {
            // Cargar todos y paginar en cliente (tenant tiene pocos procesos, <100)
            var json = await _backend.GetProcesosV2Async();
            var arr = JsonDocument.Parse(json).RootElement;
            if (arr.ValueKind != JsonValueKind.Array)
            {
                DgProcesos.ItemsSource = null;
                TxtEmpty.Visibility = Visibility.Visible;
                TxtInfo.Text = "Respuesta inesperada del servidor";
                return;
            }

            var todos = new List<Dictionary<string, object?>>();
            foreach (var p in arr.EnumerateArray())
            {
                int pid = p.TryGetProperty("id", out var id) ? id.GetInt32() : 0;
                string codigo = p.TryGetProperty("codigo", out var c) ? c.GetString() ?? "" : "";
                string nombre = p.TryGetProperty("nombre", out var n) ? n.GetString() ?? "" : "";
                string estado = p.TryGetProperty("estado", out var e) ? e.GetString() ?? "" : "";
                todos.Add(new Dictionary<string, object?> { ["id"] = pid, ["codigo"] = codigo, ["nombre"] = nombre, ["estado"] = estado });
                if (pid != 0) { try { await App.Sqlite.UpsertProcesoAsync(pid, codigo, nombre, estado, fromServer: true); } catch { } }
            }
            try { await App.Sqlite.LogAsync("sync_procesos", "", $"{todos.Count} procesos guardados local"); } catch { }

            _totalCache = todos.Count;
            todos.Sort((a, b) => string.Compare(b["codigo"]?.ToString(), a["codigo"]?.ToString(), StringComparison.Ordinal));
            if (_offset >= todos.Count) _offset = 0;
            var page = todos.Skip(_offset).Take(_limit).ToList();

            DgProcesos.ItemsSource = page;
            TxtEmpty.Visibility = todos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            var totalPages = Math.Max(1, (int)Math.Ceiling(_totalCache / (double)_limit));
            var curPage = (_offset / _limit) + 1;
            TxtInfo.Text = $"{_totalCache} proceso(s) — página {curPage}/{totalPages}";
            TxtPage.Text = $"{curPage}/{totalPages}";
            BtnPrev.IsEnabled = _offset > 0;
            BtnNext.IsEnabled = _offset + _limit < _totalCache;
        }
        catch (Exception ex)
        {
            bool offline = ex.Message.Contains("127.0.0.1:8080") || ex.Message.Contains("denegó") || ex.Message.Contains("No se puede establecer");
            if (offline)
            {
                try
                {
                    var local = await App.Sqlite.GetProcesosAsync();
                    _totalCache = local.Count;
                    if (_offset >= local.Count) _offset = 0;
                    var page = local.Skip(_offset).Take(_limit).ToList();
                    DgProcesos.ItemsSource = page;
                    TxtEmpty.Visibility = local.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                    var totalPages = Math.Max(1, (int)Math.Ceiling(_totalCache / (double)_limit));
                    var curPage = (_offset / _limit) + 1;
                    TxtInfo.Text = $"{_totalCache} proceso(s) local (offline) — página {curPage}/{totalPages}";
                    TxtPage.Text = $"{curPage}/{totalPages}";
                    BtnPrev.IsEnabled = _offset > 0;
                    BtnNext.IsEnabled = _offset + _limit < _totalCache;
                    Log("Modo offline — procesos desde SQLite local");
                    return;
                } catch (Exception ex2) { Log($"Offline sin datos: {ex2.Message}"); }
            }
            Log($"Error al cargar: {ex.Message}");
            TxtEmpty.Visibility = Visibility.Visible;
            TxtEmpty.Text = $"Error: {ex.Message}";
        }
    }

    private async void BtnRecargar_Click(object sender, RoutedEventArgs e) { _offset = 0; await CargarAsync(); }

    private async void BtnSincronizar_Click(object sender, RoutedEventArgs e)
    {
        BtnSincronizar.IsEnabled = false;
        BtnSincronizar.Content = "Sincronizando...";
        try
        {
            var n = await _backend.SyncProcesosFromRemoteAsync();
            Log($"Sincronización completa: {n} proceso(s) nuevos/actualizados desde inscripciones");
            _offset = 0;
            await CargarAsync();
        }
        catch (Exception ex) { Log($"Error sync: {ex.Message}"); MessageBox.Show(ex.Message, "Sincronizar", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { BtnSincronizar.IsEnabled = true; BtnSincronizar.Content = "Sincronizar"; }
    }

    private async void BtnNuevo_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ProcesoDialog();
        dlg.Owner = Window.GetWindow(this);
        if (dlg.ShowDialog() != true) return;
        try
        {
            await _backend.CreateProcesoV2Async(dlg.Codigo, dlg.Nombre);
            Log($"Creado proceso {dlg.Codigo} - {dlg.Nombre}");
            _offset = 0;
            await CargarAsync();
        }
        catch (Exception ex) { Log($"Error al crear: {ex.Message}"); MessageBox.Show(ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private async void BtnEditar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not Dictionary<string, object?> row) return;
        int id = Convert.ToInt32(row["id"]);
        string codigo = row["codigo"]?.ToString() ?? "";
        string nombre = row["nombre"]?.ToString() ?? "";
        var dlg = new ProcesoDialog { Codigo = codigo, Nombre = nombre, IsEdit = true };
        dlg.Owner = Window.GetWindow(this);
        if (dlg.ShowDialog() != true) return;
        try
        {
            await _backend.UpdateProcesoV2Async(id, dlg.Nombre, null);
            Log($"Actualizado proceso {codigo}");
            await CargarAsync();
        }
        catch (Exception ex) { Log($"Error al actualizar: {ex.Message}"); }
    }

    private async void BtnArchivar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not Dictionary<string, object?> row) return;
        int id = Convert.ToInt32(row["id"]);
        string estado = row["estado"]?.ToString() ?? "activo";
        string nuevo = estado == "activo" ? "archivado" : "activo";
        string codigo = row["codigo"]?.ToString() ?? id.ToString();
        if (MessageBox.Show($"¿Cambiar proceso {codigo} a {nuevo}?", "Confirmar", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            await _backend.UpdateProcesoV2Async(id, null, nuevo);
            Log($"Proceso {codigo} → {nuevo}");
            await CargarAsync();
        }
        catch (Exception ex) { Log($"Error: {ex.Message}"); }
    }

    private async void BtnPrev_Click(object sender, RoutedEventArgs e) { if (_offset >= _limit) { _offset -= _limit; await CargarAsync(); } }
    private async void BtnNext_Click(object sender, RoutedEventArgs e) { if (_offset + _limit < _totalCache) { _offset += _limit; await CargarAsync(); } }

    private void BtnLimpiarLog_Click(object sender, RoutedEventArgs e) { TxtLog.Clear(); }

    private void Log(string msg)
    {
        TxtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}\n");
        TxtLog.ScrollToEnd();
    }
}

public class ProcesoDialog : Window
{
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public bool IsEdit { get; set; }

    private System.Windows.Controls.TextBox TxtCodigo = null!;
    private System.Windows.Controls.TextBox TxtNombre = null!;

    public ProcesoDialog()
    {
        Title = IsEdit ? "Editar proceso" : "Nuevo proceso";
        Width = 440; Height = 340; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize; Background = (System.Windows.Media.Brush)(System.Windows.Application.Current.TryFindResource("BgMainBrush") ?? System.Windows.Media.Brushes.White);
        WindowStyle = WindowStyle.SingleBorderWindow;
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "Código (ej. 6)", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,0,0,8) });
        TxtCodigo = new System.Windows.Controls.TextBox { Padding = new Thickness(10,8,10,8), Margin = new Thickness(0,0,0,16) };
        panel.Children.Add(TxtCodigo);
        panel.Children.Add(new TextBlock { Text = "Nombre", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,0,0,8) });
        TxtNombre = new System.Windows.Controls.TextBox { Padding = new Thickness(10,8,10,8), Margin = new Thickness(0,0,0,8) };
        panel.Children.Add(TxtNombre);
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,20,0,0) };
        var bOk = new Button { Content = "Guardar", Padding = new Thickness(18,7,18,7), Margin = new Thickness(0,0,10,0), IsDefault = true };
        var bCancel = new Button { Content = "Cancelar", Padding = new Thickness(18,7,18,7), IsCancel = true };
        bOk.Click += (_, _) => { Codigo = TxtCodigo.Text.Trim(); Nombre = TxtNombre.Text.Trim(); if (string.IsNullOrEmpty(Codigo) || string.IsNullOrEmpty(Nombre)) { MessageBox.Show("Complete código y nombre"); return; } DialogResult = true; Close(); };
        bCancel.Click += (_, _) => { DialogResult = false; Close(); };
        btns.Children.Add(bOk); btns.Children.Add(bCancel);
        panel.Children.Add(btns);
        Content = panel;
        KeyDown += (s,e) => { if (e.Key == System.Windows.Input.Key.Escape) { DialogResult = false; Close(); } };
        Loaded += (_, _) => { TxtCodigo.Text = Codigo; TxtNombre.Text = Nombre; TxtCodigo.IsReadOnly = IsEdit; if (!IsEdit) TxtCodigo.Focus(); else TxtNombre.Focus(); };
    }
}
