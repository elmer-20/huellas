using System;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AdmisionBiometrica.Views;

public partial class VerifyView : UserControl
{
    private readonly ScannerService _scanner;
    private readonly BackendService _backend;
    private byte[]? _huella;

    public VerifyView(ScannerService scanner, BackendService backend)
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
        BtnVerify.IsEnabled = _huella != null;
    }

    private void BtnFile_Click(object sender, RoutedEventArgs e)
    {
        _huella = ImageHelper.LoadFromFile(ImgHuella);
        BtnVerify.IsEnabled = _huella != null;
    }

    private async void BtnVerify_Click(object sender, RoutedEventArgs e)
    {
        if (_huella == null || string.IsNullOrEmpty(TxtPostulanteId.Text)) return;

        BtnVerify.IsEnabled = false;
        BtnVerify.Content = "⏳ Verificando...";
        ResultPanel.Visibility = Visibility.Collapsed;

        try
        {
            var id = int.Parse(TxtPostulanteId.Text);
            var mano = RbDerecha.IsChecked == true ? "derecha" : "izquierda";
            var dpi = int.Parse(string.IsNullOrEmpty(TxtDpi.Text) ? "500" : TxtDpi.Text);

            var result = await _backend.VerifyAsync(id, _huella, mano, dpi);
            var json = JsonDocument.Parse(result).RootElement;
            var matched = json.GetProperty("matched").GetBoolean();
            var score = json.GetProperty("score").GetDouble();

            ResultPanel.Visibility = Visibility.Visible;

            if (matched)
            {
                ResultText.Text = $"✅ Verificación exitosa — ID: {id}";
                ResultText.Foreground = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
                ResultDetail.Text = $"Score: {score}";
            }
            else
            {
                ResultText.Text = $"❌ No coincide — ID: {id}";
                ResultText.Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                ResultDetail.Text = $"Score: {score} (por debajo del threshold)";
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
            BtnVerify.IsEnabled = true;
            BtnVerify.Content = "✅ Verificar";
        }
    }
}
