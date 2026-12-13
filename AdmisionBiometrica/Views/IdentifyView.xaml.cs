using System;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AdmisionBiometrica.Views;

public partial class IdentifyView : UserControl
{
    private readonly ScannerService _scanner;
    private readonly BackendService _backend;
    private byte[]? _huella;

    public IdentifyView(ScannerService scanner, BackendService backend)
    {
        InitializeComponent();
        _scanner = scanner;
        _backend = backend;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Q)
            {
                if (RbDerecha.IsChecked == true)
                {
                    RbDerecha.IsChecked = false;
                    RbIzquierda.IsChecked = true;
                }
                else
                {
                    RbIzquierda.IsChecked = false;
                    RbDerecha.IsChecked = true;
                }
                e.Handled = true;
            }
        };
        Loaded += (_, _) => Focus();
    }

    private async void BtnScan_Click(object sender, RoutedEventArgs e)
    {
        _huella = await ScanHelper.ScanAsync(_scanner, ImgHuella, BtnScan, this);
        BtnIdentify.IsEnabled = _huella != null;
    }

    private void BtnFile_Click(object sender, RoutedEventArgs e)
    {
        _huella = ImageHelper.LoadFromFile(ImgHuella);
        BtnIdentify.IsEnabled = _huella != null;
    }

    private async void BtnIdentify_Click(object sender, RoutedEventArgs e)
    {
        if (_huella == null) return;

        BtnIdentify.IsEnabled = false;
        BtnIdentify.Content = "⏳ Buscando...";
        ResultPanel.Visibility = Visibility.Collapsed;

        try
        {
            var mano = RbDerecha.IsChecked == true ? "derecha" : "izquierda";
            var threshold = double.Parse(string.IsNullOrEmpty(TxtThreshold.Text) ? "40" : TxtThreshold.Text);
            var dpi = int.Parse(string.IsNullOrEmpty(TxtDpi.Text) ? "500" : TxtDpi.Text);

            var result = await _backend.IdentifyAsync(_huella, mano, threshold, dpi);
            var json = JsonDocument.Parse(result).RootElement;
            var matched = json.GetProperty("matched").GetBoolean();

            ResultPanel.Visibility = Visibility.Visible;

            if (matched)
            {
                var id = json.GetProperty("postulante_id").GetInt32();
                var doc = json.GetProperty("documento").GetString();
                var score = json.GetProperty("score").GetDouble();

                ResultText.Text = $"✅ Match encontrado — ID: {id}, Doc: {doc}";
                ResultText.Foreground = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
                ResultDetail.Text = $"Score: {score} (threshold: {threshold})";
            }
            else
            {
                ResultText.Text = "❌ No se encontró coincidencia";
                ResultText.Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                ResultDetail.Text = "La huella no coincide con ningún postulante";
            }
        }
        catch (Exception ex)
        {
            ResultPanel.Visibility = Visibility.Visible;
            ResultText.Text = $"❌ Error: {ex.Message}";
            ResultText.Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
            ResultDetail.Text = "";
        }
        finally
        {
            BtnIdentify.IsEnabled = true;
            BtnIdentify.Content = "🔍 Buscar";
        }
    }
}
