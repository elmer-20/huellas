using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace AdmisionBiometrica.Views;
public partial class AuditoriaView : UserControl
{
    private readonly BackendService _backend;
    public AuditoriaView(BackendService backend)
    {
        InitializeComponent();
        _backend = backend;
        Loaded += async (_,_) => await CargarAsync();
    }
    private async void BtnRecargar_Click(object sender, RoutedEventArgs e) => await CargarAsync();
    private async void CmbAccion_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        await CargarAsync();
    }
    private async Task CargarAsync()
    {
        if (CmbAccion == null || DgLogs == null || TxtInfo == null) return;
        try
        {
            string accion = "";
            if (CmbAccion.SelectedIndex > 0 && CmbAccion.SelectedItem is ComboBoxItem ci) accion = ci.Content?.ToString() ?? "";
            var json = await _backend.GetAuditoriaAsync(accion, 100, 0);
            var doc = JsonDocument.Parse(json).RootElement;
            var total = doc.TryGetProperty("total", out var t) ? t.GetInt32() : 0;
            var data = doc.GetProperty("data");
            var list = new List<Dictionary<string,object?>>();
            foreach (var r in data.EnumerateArray())
            {
                var d = new Dictionary<string,object?>();
                d["fecha"] = r.TryGetProperty("fecha", out var f) ? f.GetString()?.Substring(0,19).Replace("T"," ") : "";
                d["accion"] = r.TryGetProperty("accion", out var a) ? a.GetString() : "";
                d["actor"] = r.TryGetProperty("actor", out var ac) ? ac.GetString() : "";
                d["persona_id"] = r.TryGetProperty("persona_id", out var p) && p.ValueKind != JsonValueKind.Null ? p.GetInt32().ToString() : "-";
                d["endpoint"] = r.TryGetProperty("endpoint", out var e) ? e.GetString() : "";
                d["ip"] = r.TryGetProperty("ip", out var ip) ? ip.GetString() : "";
                string metaStr = "";
                if (r.TryGetProperty("metadatos", out var m) && m.ValueKind == JsonValueKind.Object)
                {
                    try {
                        var parts = new System.Collections.Generic.List<string>();
                        foreach (var kv in m.EnumerateObject()){
                            string v = kv.Value.ValueKind==JsonValueKind.String? kv.Value.GetString()??"" : kv.Value.ToString();
                            if (v.Length>28) v=v.Substring(0,28)+"…";
                            parts.Add($"{kv.Name}: {v}");
                        }
                        metaStr = string.Join(" • ", parts);
                    } catch { metaStr = m.ToString(); }
                }
                else if (r.TryGetProperty("metadatos", out var m2) && m2.ValueKind != JsonValueKind.Null)
                    metaStr = m2.ToString();
                d["metadatos_str"] = metaStr;
                d["metadatos_raw"] = r.TryGetProperty("metadatos", out var mr) ? mr.ToString() : "";
                list.Add(d);
            }
            DgLogs.ItemsSource = list;
            TxtInfo.Text = $"{total} registro(s)";
        } catch (Exception ex) { TxtInfo.Text = ex.Message; }
    }
    private async void BtnVerDetalle_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not Dictionary<string,object?> row) return;
        string meta = row.GetValueOrDefault("metadatos_raw")?.ToString() ?? "";
        string persona = row.GetValueOrDefault("persona_id")?.ToString() ?? "";
        // intentar extraer huella_id de metadatos
        try
        {
            var doc = System.Text.Json.JsonDocument.Parse(meta);
            int hid = 0;
            if (doc.RootElement.TryGetProperty("huella_observada_id", out var ho)) hid = ho.GetInt32();
            else if (doc.RootElement.TryGetProperty("huella_id", out var h)) hid = h.GetInt32();
            else if (doc.RootElement.TryGetProperty("huellaId", out var h2)) hid = h2.GetInt32();
            else if (doc.RootElement.TryGetProperty("match_con_id", out var mc)) hid = mc.GetInt32();
            if (hid != 0)
            {
                var img = await _backend.GetHuellaImagenAsync(hid);
                if (img != null) { var w=new Window{Title=$"Huella {hid} (persona {persona})", Width=380, Height=480, WindowStartupLocation=WindowStartupLocation.CenterOwner, Owner=Window.GetWindow(this)}; var bmp=new System.Windows.Media.Imaging.BitmapImage(); bmp.BeginInit(); bmp.StreamSource=new System.IO.MemoryStream(img); bmp.CacheOption=System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bmp.EndInit(); bmp.Freeze(); w.Content=new System.Windows.Controls.Image{ Source=bmp, Stretch=System.Windows.Media.Stretch.Uniform, Margin=new Thickness(12)}; w.PreviewKeyDown += (s,ev)=>{if(ev.Key==System.Windows.Input.Key.Escape) w.Close();}; w.ShowDialog(); return; }
            }
        } catch { }
        MessageBox.Show(meta, "Detalle log", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
