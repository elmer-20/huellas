using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace AdmisionBiometrica.Views;

public partial class AdminConfigView : UserControl
{
    private readonly BackendService _backend;
    public AdminConfigView(BackendService backend)
    {
        InitializeComponent();
        _backend = backend;
        Loaded += async (_, _) => await CargarAsync();
    }

    private async Task CargarAsync()
    {
        try
        {
            var json = await _backend.GetTenantConfigAsync();
            var cfg = JsonDocument.Parse(json).RootElement;
            TxtUmbral.Text = cfg.TryGetProperty("umbral", out var u) ? u.GetDouble().ToString() : "40";
            TxtDpi.Text = cfg.TryGetProperty("dpi_defecto", out var d) ? d.GetInt32().ToString() : "500";
            TxtMaxMb.Text = cfg.TryGetProperty("max_mb_archivo", out var m) ? m.GetInt32().ToString() : "10";
            TxtLimiteTasa.Text = cfg.TryGetProperty("limite_tasa", out var l) ? l.GetInt32().ToString() : "100";
            ChkAutoValidar.IsChecked = cfg.TryGetProperty("auto_validar", out var av) && av.GetBoolean();
            ChkUnaHuella.IsChecked = cfg.TryGetProperty("una_huella_por_dedo", out var uh) && uh.GetBoolean();
            ChkBloquear.IsChecked = cfg.TryGetProperty("bloquear_inconsistentes", out var bl) && bl.GetBoolean();
            ChkObservar.IsChecked = cfg.TryGetProperty("observar_inconsistentes", out var ob) ? ob.GetBoolean() : true;
            ChkIncluir.IsChecked = cfg.TryGetProperty("incluir_observadas_en_busqueda", out var inc) && inc.GetBoolean();
            Log("Configuración cargada");
        }
        catch (Exception ex) { Log($"Error cargar: {ex.Message}"); }
    }

    private async void BtnRecargar_Click(object sender, RoutedEventArgs e) => await CargarAsync();

    private async void BtnGuardar_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!double.TryParse(TxtUmbral.Text, out var umbral)) throw new Exception("Umbral inválido");
            if (!int.TryParse(TxtDpi.Text, out var dpi)) throw new Exception("DPI inválido");
            if (!int.TryParse(TxtMaxMb.Text, out var maxMb)) throw new Exception("Máx MB inválido");
            if (!int.TryParse(TxtLimiteTasa.Text, out var limite)) throw new Exception("Límite inválido");
            var cfg = new Dictionary<string, object>
            {
                ["umbral"] = umbral,
                ["dpi_defecto"] = dpi,
                ["max_mb_archivo"] = maxMb,
                ["limite_tasa"] = limite,
                ["auto_validar"] = ChkAutoValidar.IsChecked == true,
                ["una_huella_por_dedo"] = ChkUnaHuella.IsChecked == true,
                ["bloquear_inconsistentes"] = ChkBloquear.IsChecked == true,
                ["observar_inconsistentes"] = ChkObservar.IsChecked == true,
                ["incluir_observadas_en_busqueda"] = ChkIncluir.IsChecked == true,
            };
            await _backend.UpdateTenantConfigAsync(cfg);
            Log("Configuración guardada correctamente");
            MessageBox.Show("Configuración guardada", "Admin", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { Log($"Error guardar: {ex.Message}"); MessageBox.Show(ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void Log(string msg) { TxtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}\n"); TxtLog.ScrollToEnd(); }
}
