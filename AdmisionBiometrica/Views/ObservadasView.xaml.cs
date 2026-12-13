using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.IO;

namespace AdmisionBiometrica.Views;

public partial class ObservadasView : UserControl
{
    private readonly BackendService _backend;
    private int _offset = 0;
    private int _limit = 25;
    private int _total = 0;

    public ObservadasView(BackendService backend)
    {
        InitializeComponent();
        _backend = backend;
        Loaded += async (_, _) => await CargarAsync();
    }

    private async Task CargarAsync()
    {
        try
        {
            string? mano = null;
            if (CmbFiltroMano.SelectedIndex == 1) mano = "derecha";
            else if (CmbFiltroMano.SelectedIndex == 2) mano = "izquierda";
            var json = await _backend.GetHuellasObservadasAsync(_limit, _offset);
            // Backend returns {total, data:[...]} with mano/dedo filter ignored for now, filter client side if needed
            var doc = JsonDocument.Parse(json).RootElement;
            var total = doc.TryGetProperty("total", out var t) ? t.GetInt32() : 0;
            var data = doc.GetProperty("data");
            var list = new List<Dictionary<string, object?>>();
            foreach (var item in data.EnumerateArray())
            {
                if (mano != null && item.TryGetProperty("mano", out var mEl) && mEl.GetString() != mano) continue;
                var dict = new Dictionary<string, object?>();
                foreach (var prop in item.EnumerateObject())
                {
                    dict[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.Number => prop.Value.TryGetInt32(out var iv) ? iv : prop.Value.GetDouble(),
                        JsonValueKind.String => prop.Value.GetString(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => prop.Value.ToString()
                    };
                }
                // Flatten for DataGrid
                dict["nombres"] = $"{dict.GetValueOrDefault("nombres")} {dict.GetValueOrDefault("apellidos")}".Trim();
                list.Add(dict);
            }
            _total = total;
            DgObservadas.ItemsSource = list;
            TxtEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            var totalPages = Math.Max(1, (int)Math.Ceiling(_total / (double)_limit));
            var curPage = (_offset / _limit) + 1;
            TxtInfo.Text = $"{_total} observada(s) — página {curPage}/{totalPages}";
            TxtPage.Text = $"{curPage}/{totalPages}";
            BtnPrev.IsEnabled = _offset > 0;
            BtnNext.IsEnabled = _offset + _limit < _total;
        }
        catch (Exception ex) { Log($"Error: {ex.Message}"); }
    }

    private async void BtnRecargar_Click(object sender, RoutedEventArgs e) { _offset = 0; await CargarAsync(); }
    private async void TxtBuscarDni_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        string q = (TxtBuscarDni.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(q)) { _offset = 0; await CargarAsync(); return; }
        if (DgObservadas.ItemsSource is System.Collections.IEnumerable items)
        {
            var filtrada = new List<Dictionary<string, object?>>();
            foreach (var it in items)
                if (it is Dictionary<string, object?> d && (d.GetValueOrDefault("documento")?.ToString() ?? "").Contains(q))
                    filtrada.Add(d);
            DgObservadas.ItemsSource = filtrada;
            TxtEmpty.Visibility = filtrada.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
    private async void BtnGestionar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not Dictionary<string, object?> row) return;
        string dni = row.GetValueOrDefault("documento")?.ToString() ?? "";
        if (string.IsNullOrWhiteSpace(dni)) return;
        string nom = row.GetValueOrDefault("nombres")?.ToString() ?? "";
        var win = new GestionarPostulanteWindow(_backend, dni, nom, "", ActiveProcess.Required.Id);
        win.Owner = Window.GetWindow(this);
        win.ShowDialog();
        if (win.HuboCambios) await CargarAsync();
    }
    private async void FiltroChanged(object sender, SelectionChangedEventArgs e)
    {
        // El ComboBox dispara SelectionChanged durante InitializeComponent (selección automática
        // del primer ítem), cuando los controles aún no existen; ignorar hasta estar cargado.
        if (!IsLoaded) return;
        _offset = 0;
        await CargarAsync();
    }
    private async void BtnPrev_Click(object sender, RoutedEventArgs e) { if (_offset >= _limit) { _offset -= _limit; await CargarAsync(); } }
    private async void BtnNext_Click(object sender, RoutedEventArgs e) { if (_offset + _limit < _total) { _offset += _limit; await CargarAsync(); } }

    private async void BtnAprobar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not Dictionary<string, object?> row) return;
        int id = Convert.ToInt32(row["id"]);
        if (MessageBox.Show($"¿Aprobar huella {id} como referencia?", "Aprobar", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { await _backend.ResolverHuellaObservadaAsync(id, "aprobar"); Log($"Aprobada {id}"); await CargarAsync(); }
        catch (Exception ex) { Log($"Error aprobar: {ex.Message}"); MessageBox.Show(ex.Message); }
    }

    private async void BtnRechazar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not Dictionary<string, object?> row) return;
        int id = Convert.ToInt32(row["id"]);
        if (MessageBox.Show($"¿Rechazar y eliminar huella {id}?", "Rechazar", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try { await _backend.ResolverHuellaObservadaAsync(id, "rechazar"); Log($"Rechazada {id}"); await CargarAsync(); }
        catch (Exception ex) { Log($"Error rechazar: {ex.Message}"); }
    }

    private async void BtnVer_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not Dictionary<string, object?> row) return;
        int id = Convert.ToInt32(row["id"]);
        try
        {
            var img = await _backend.GetHuellaImagenAsync(id);
            if (img == null) { MessageBox.Show("Sin imagen"); return; }
            var win = new Window { Title = $"Huella {id}", Width = 400, Height = 500, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Window.GetWindow(this) };
            var bmp = new BitmapImage(); bmp.BeginInit(); bmp.StreamSource = new MemoryStream(img); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.EndInit(); bmp.Freeze();
            win.Content = new System.Windows.Controls.Image { Source = bmp, Stretch = System.Windows.Media.Stretch.Uniform, Margin = new Thickness(12) };
            win.ShowDialog();
        }
        catch (Exception ex) { Log($"Ver: {ex.Message}"); }
    }

    private void Log(string msg)
    {
        if (TxtLog is null) return; // puede llamarse antes de que InitializeComponent termine
        TxtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}\n");
        TxtLog.ScrollToEnd();
    }
}
