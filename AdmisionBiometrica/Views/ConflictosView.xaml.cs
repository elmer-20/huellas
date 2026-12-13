using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace AdmisionBiometrica.Views;
public partial class ConflictosView : UserControl
{
    private readonly BackendService _backend;
    public ConflictosView(BackendService backend) { InitializeComponent(); _backend = backend; Loaded += async (_,_) => await CargarAsync(); }
    private async void BtnRecargar_Click(object sender, RoutedEventArgs e) => await CargarAsync();
    private async Task CargarAsync()
    {
        try
        {
            var list = await App.Sqlite.GetConflictsAsync();
            list = list.Where(r => Convert.ToInt32(r.GetValueOrDefault("proceso_id") ?? 0) == ActiveProcess.Required.Id).ToList();
            foreach (var r in list)
            {
                int pid = 0; try { pid = Convert.ToInt32(r["proceso_id"] ?? 0); } catch { }
                try { r["proceso_nombre"] = await App.Sqlite.GetNombreProcesoLocalAsync(pid); } catch { r["proceso_nombre"] = pid.ToString(); }
            }
            DgConflictos.ItemsSource = list;
            TxtInfo.Text = $"{list.Count} conflicto(s) — rechazados por el servidor (409)";
        } catch (Exception ex) { TxtInfo.Text = ex.Message; }
    }
    private async void BtnVer_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not Dictionary<string,object?> row) return;
        string path = row.GetValueOrDefault("imagen_path")?.ToString() ?? "";
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)) { MessageBox.Show("Sin imagen local"); return; }
        try
        {
            var bytes = await Services.LocalCrypto.ReadDecryptedAsync(path);
            var w = new Window { Title = $"Conflicto {row["documento"]} {row["mano"]}", Width = 380, Height = 480, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Window.GetWindow(this) };
            var bmp = new System.Windows.Media.Imaging.BitmapImage(); bmp.BeginInit(); bmp.StreamSource = new System.IO.MemoryStream(bytes); bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bmp.EndInit(); bmp.Freeze();
            w.Content = new System.Windows.Controls.Image { Source = bmp, Stretch = System.Windows.Media.Stretch.Uniform, Margin = new Thickness(12) };
            w.PreviewKeyDown += (s,ev) => { if (ev.Key == System.Windows.Input.Key.Escape) w.Close(); };
            w.ShowDialog();
        } catch (Exception ex) { MessageBox.Show(ex.Message); }
    }
    private async void BtnReintentar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not Dictionary<string,object?> row) return;
        string uuid = row.GetValueOrDefault("client_uuid")?.ToString() ?? "";
        if (string.IsNullOrWhiteSpace(uuid)) return;
        await App.Sqlite.MarkOutboxAsync(uuid, "pending", "reintento manual");
        await CargarAsync();
    }
    private async void BtnDescartar_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not Dictionary<string,object?> row) return;
        string uuid = row.GetValueOrDefault("client_uuid")?.ToString() ?? "";
        if (MessageBox.Show("¿Descartar este conflicto? No se subirá.", "Descartar", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await App.Sqlite.DeleteOutboxAsync(uuid);
        await CargarAsync();
    }
}
