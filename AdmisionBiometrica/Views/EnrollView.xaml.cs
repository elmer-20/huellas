using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace AdmisionBiometrica.Views;

public partial class EnrollView : UserControl
{
    private readonly ScannerService _scanner;
    private readonly BackendService _backend;

    private byte[]? _huellaDerecha;
    private byte[]? _huellaIzquierda;

    public EnrollView(ScannerService scanner, BackendService backend)
    {
        InitializeComponent();
        _scanner = scanner;
        _backend = backend;
    }

    private async void BtnScanDerecha_Click(object sender, RoutedEventArgs e)
    {
        _huellaDerecha = await ScanHelper.ScanAsync(_scanner, ImgDerecha, BtnScanDerecha, this);
        CheckReady();
    }

    private async void BtnScanIzquierda_Click(object sender, RoutedEventArgs e)
    {
        _huellaIzquierda = await ScanHelper.ScanAsync(_scanner, ImgIzquierda, BtnScanIzquierda, this);
        CheckReady();
    }

    private void BtnFileDerecha_Click(object sender, RoutedEventArgs e)
    {
        _huellaDerecha = ImageHelper.LoadFromFile(ImgDerecha);
        CheckReady();
    }

    private void BtnFileIzquierda_Click(object sender, RoutedEventArgs e)
    {
        _huellaIzquierda = ImageHelper.LoadFromFile(ImgIzquierda);
        CheckReady();
    }

    private void CheckReady()
    {
        BtnEnroll.IsEnabled = _huellaDerecha != null && _huellaIzquierda != null;
    }

    private async void BtnEnroll_Click(object sender, RoutedEventArgs e)
    {
        if (_huellaDerecha == null || _huellaIzquierda == null) return;

        BtnEnroll.IsEnabled = false;
        BtnEnroll.Content = "⏳ Guardando...";

        try
        {
            var result = await _backend.EnrollAsync(
                TxtDocumento.Text, _huellaDerecha, _huellaIzquierda, 500);

            var json = JsonDocument.Parse(result).RootElement;
            var id = json.GetProperty("id").GetInt32();
            var doc = json.GetProperty("documento").GetString();

            ResultPanel.Visibility = Visibility.Visible;
            ResultText.Text = $"✅ Postulante enrolado — ID: {id}, Doc: {doc}";
            ResultText.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81));
        }
        catch (Exception ex)
        {
            ResultPanel.Visibility = Visibility.Visible;
            ResultText.Text = $"❌ Error: {ex.Message}";
            ResultText.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xEF, 0x44, 0x44));
        }
        finally
        {
            BtnEnroll.IsEnabled = true;
            BtnEnroll.Content = "✓ Enrolar Postulante";
        }
    }
}

/// <summary>
/// Helper compartido para cargar imágenes desde archivo.
/// </summary>
public static class ImageHelper
{
    public static byte[]? LoadFromFile(Image target)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Seleccionar imagen de huella",
            Filter = "Imágenes|*.png;*.jpg;*.jpeg;*.bmp|Todos los archivos|*.*"
        };

        if (dialog.ShowDialog() != true)
            return null;

        var bytes = File.ReadAllBytes(dialog.FileName);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.StreamSource = new MemoryStream(bytes);
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.EndInit();
        bitmap.Freeze();
        target.Source = bitmap;
        return bytes;
    }
}

/// <summary>
/// Helper compartido para captura de huellas desde cualquier vista.
/// </summary>
public static class ScanHelper
{
    public static async Task<byte[]?> ScanAsync(ScannerService scanner, Image imageControl, Button btn, FrameworkElement view)
    {
        try
        {
            btn.IsEnabled = false;
            var originalContent = btn.Content;
            btn.Content = "⏳ Coloque su dedo sobre el scanner...";

            // Todo (abrir, capturar, cerrar) en un solo hilo secundario
            byte[]? png = await Task.Run(() => scanner.CaptureOnce());

            if (png == null)
            {
                MessageBox.Show($"No se pudo capturar la imagen (Error code: {scanner.LastErrorCode}).\nVerifique que el scanner esté conectado y coloque el dedo.",
                                "Captura", MessageBoxButton.OK, MessageBoxImage.Warning);
                btn.IsEnabled = true;
                btn.Content = originalContent;
                return null;
            }

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.StreamSource = new MemoryStream(png);
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();
            imageControl.Source = bitmap;

            btn.IsEnabled = true;
            btn.Content = originalContent;
            return png;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Error al capturar: {ex.Message}", "Error",
                            MessageBoxButton.OK, MessageBoxImage.Error);
            btn.IsEnabled = true;
            return null;
        }
    }
}
