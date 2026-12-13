using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace AdmisionBiometrica.Views;
public partial class ArchivosView : UserControl
{
    private readonly BackendService _backend;
    public ArchivosView(BackendService backend){ InitializeComponent(); _backend=backend; Loaded+=async(_,_)=>await CargarAsync(); }
    private async void BtnRecargar_Click(object sender, RoutedEventArgs e)=>await CargarAsync();
    private async void BtnCifrar_Click(object sender, RoutedEventArgs e)
    {
        BtnCifrar.IsEnabled = false; BtnCifrar.Content = "Cifrando...";
        try
        {
            var (total, cifrados) = await Services.LocalCrypto.EncryptExistingPngCacheAsync();
            TxtInfo.Text = $"Revisados: {total}, cifrados ahora: {cifrados}";
            MessageBox.Show($"PNGs revisados: {total}\nCifrados ahora: {cifrados}\nLos nuevos ya se guardan cifrados.", "Cifrar existentes", MessageBoxButton.OK, MessageBoxImage.Information);
        } catch (Exception ex) { MessageBox.Show(ex.Message); }
        finally { BtnCifrar.IsEnabled = true; BtnCifrar.Content = "Cifrar existentes"; }
    }
    private async void BtnSyncPng_Click(object sender, RoutedEventArgs e)
    {
        BtnSyncPng.IsEnabled=false; BtnSyncPng.Content="Sincronizando...";
        try
        {
            var json = await _backend.GetHuellasAsync(150,0);
            var doc = JsonDocument.Parse(json).RootElement;
            var data = doc.GetProperty("data");
            int ok=0;
            foreach (var h in data.EnumerateArray())
            {
                int id = h.TryGetProperty("id", out var idEl)? idEl.GetInt32():0;
                if (id==0) continue;
                try { var img = await _backend.GetHuellaImagenAsync(id); if (img!=null && img.Length>0) { var dir = Services.DesktopStorage.FingerprintCache; System.IO.Directory.CreateDirectory(dir); await Services.LocalCrypto.WriteEncryptedAsync(System.IO.Path.Combine(dir, $"{id}.png"), img); ok++; } } catch {}
            }
            TxtInfo.Text = $"PNGs sincronizados: {ok}";
            MessageBox.Show($"Se sincronizaron {ok} PNGs a %LOCALAPPDATA%\\AdmisionBiometrica\\png_cache","Sincronizar PNGs",MessageBoxButton.OK,MessageBoxImage.Information);
        } catch (Exception ex){ MessageBox.Show(ex.Message); }
        finally { BtnSyncPng.IsEnabled=true; BtnSyncPng.Content="Sincronizar PNGs"; }
    }
    private async Task CargarAsync()
    {
        try
        {
            var json = await _backend.GetHuellasAsync(100,0);
            var doc = JsonDocument.Parse(json).RootElement;
            var total = doc.TryGetProperty("total", out var t)? t.GetInt32():0;
            var data = doc.GetProperty("data");
            var list=new List<Dictionary<string,object?>>();
            foreach(var r in data.EnumerateArray()){
                var d=new Dictionary<string,object?>();
                d["id"]=r.TryGetProperty("id", out var id)? id.GetInt32():0;
                d["documento"]=r.TryGetProperty("documento", out var docu)? docu.GetString():"";
                d["mano_dedo"]=$"{(r.TryGetProperty("mano",out var m)?m.GetString():"")} {(r.TryGetProperty("dedo",out var de)?de.GetString():"")}";
                int pidInt = 0;
                if (r.TryGetProperty("proceso_id", out var pid) && pid.ValueKind == JsonValueKind.Number) pidInt = pid.GetInt32();
                string nombreProc = "—";
                try { nombreProc = await _backend.GetNombreProcesoAsync(pidInt); } catch { }
                d["proceso_id"]=nombreProc;
                d["estado_consistencia"]=r.TryGetProperty("estado_consistencia", out var ec)? ec.GetString():"";
                d["tiene_imagen"]=r.TryGetProperty("imagen_path", out var ip) && !string.IsNullOrEmpty(ip.GetString())? "Sí":"No";
                list.Add(d);
            }
            DgArchivos.ItemsSource=list;
            TxtInfo.Text=$"{total} huella(s)";
        } catch(Exception ex){ TxtInfo.Text=ex.Message; }
    }
    private async void BtnVer_Click(object sender, RoutedEventArgs e)
    {
        if((sender as Button)?.Tag is not Dictionary<string,object?> row) return;
        int id=Convert.ToInt32(row["id"]);
        try{ var img=await _backend.GetHuellaImagenAsync(id); if(img==null){MessageBox.Show("Sin imagen en disco");return;} var w=new Window{Title=$"Huella {id}", Width=380, Height=480, WindowStartupLocation=WindowStartupLocation.CenterOwner, Owner=Window.GetWindow(this)}; var bmp=new System.Windows.Media.Imaging.BitmapImage(); bmp.BeginInit(); bmp.StreamSource=new System.IO.MemoryStream(img); bmp.CacheOption=System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; bmp.EndInit(); bmp.Freeze(); w.Content=new System.Windows.Controls.Image{ Source=bmp, Stretch=System.Windows.Media.Stretch.Uniform, Margin=new Thickness(12)}; w.PreviewKeyDown+=(s,ev)=>{if(ev.Key==System.Windows.Input.Key.Escape) w.Close();}; w.ShowDialog(); } catch(Exception ex){ MessageBox.Show(ex.Message); }
    }
}
