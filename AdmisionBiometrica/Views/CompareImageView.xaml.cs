using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;

namespace AdmisionBiometrica.Views;

public partial class CompareImageView : UserControl
{
    private readonly ScannerService _scanner;
    private readonly BackendService _backend;

    private byte[]? _huella1;
    private byte[]? _huella2;
    private double _zoom1 = 1, _zoomC = 1, _zoom2 = 1;
    private TranslateTransform? _dragTx;
    private System.Windows.Point _dragLast;

    public CompareImageView(ScannerService scanner, BackendService backend)
    {
        InitializeComponent();
        _scanner = scanner;
        _backend = backend;
        AplicarVisibilidadCapas();
    }

    private async void BtnScan1_Click(object sender, RoutedEventArgs e)
    {
        _huella1 = await ScanHelper.ScanAsync(_scanner, ImgHuella1, BtnScan1, this);
        if (_huella1 != null)
            ImgLayer1.Source = FingerprintVisualAnalyzer.ExtractLayer(_huella1, cyan: false);
        CheckReady();
    }

    private async void BtnScan2_Click(object sender, RoutedEventArgs e)
    {
        _huella2 = await ScanHelper.ScanAsync(_scanner, ImgHuella2, BtnScan2, this);
        if (_huella2 != null)
            ImgLayer2.Source = FingerprintVisualAnalyzer.ExtractLayer(_huella2, cyan: true);
        CheckReady();
    }

    private void BtnFile1_Click(object sender, RoutedEventArgs e)
    {
        _huella1 = ImageHelper.LoadFromFile(ImgHuella1);
        if (_huella1 != null)
            ImgLayer1.Source = FingerprintVisualAnalyzer.ExtractLayer(_huella1, cyan: false);
        CheckReady();
    }

    private void BtnFile2_Click(object sender, RoutedEventArgs e)
    {
        _huella2 = ImageHelper.LoadFromFile(ImgHuella2);
        if (_huella2 != null)
            ImgLayer2.Source = FingerprintVisualAnalyzer.ExtractLayer(_huella2, cyan: true);
        CheckReady();
    }

    private void CheckReady() => BtnCompare.IsEnabled = _huella1 != null && _huella2 != null;

    private async void BtnCompare_Click(object sender, RoutedEventArgs e)
    {
        if (_huella1 == null || _huella2 == null) return;

        BtnCompare.IsEnabled = false;
        BtnCompare.Content = "Comparando...";

        try
        {
            var dpi = int.Parse(string.IsNullOrEmpty(TxtDpi.Text) ? "500" : TxtDpi.Text);
            var threshold = double.Parse(string.IsNullOrEmpty(TxtThreshold.Text) ? "40" : TxtThreshold.Text);
            var result = await _backend.CompareImagesAsync(_huella1, _huella2, dpi, threshold);
            var json = JsonDocument.Parse(result).RootElement;
            var matched = json.GetProperty("matched").GetBoolean();
            var score = json.GetProperty("score").GetDouble();

            if (matched)
            {
                ResultIcon.Text = "OK";
                ResultIcon.Foreground = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
                ResultText.Text = "Las huellas coinciden";
                ResultText.Foreground = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
                ResultDetail.Text = $"Score {score:0.##}  ·  umbral {threshold:0.##}";
            }
            else
            {
                ResultIcon.Text = "X";
                ResultIcon.Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                ResultText.Text = "No coinciden";
                ResultText.Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                ResultDetail.Text = $"Score {score:0.##}  ·  bajo umbral {threshold:0.##}";
            }

            var fusion = await Task.Run(() => FingerprintVisualAnalyzer.BuildFusion(_huella1, _huella2));
            ImgFusion.Source = fusion.Image;
            FusionLeyenda.Text = $"Magenta = huella 1  ·  Verde = huella 2  ·  Blanco = coinciden ({fusion.OverlapPct:0}%).";

            MostrarDetalleVisual(matched, score, threshold, fusion.OverlapPct);
            ResultPanel.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            ResultPanel.Visibility = Visibility.Visible;
            ResultIcon.Text = "!";
            ResultIcon.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            ResultText.Text = "Error al comparar";
            ResultText.Foreground = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
            ResultDetail.Text = ex.Message;
        }
        finally
        {
            BtnCompare.IsEnabled = true;
            BtnCompare.Content = "Comparar";
        }
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not string which) return;
        ZoomSet(which, ZoomGet(which) * 1.25);
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not string which) return;
        ZoomSet(which, ZoomGet(which) / 1.25);
    }

    private void ZoomReset_Down(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && sender is TextBlock tb && tb.Tag is string which) ZoomSet(which, 1);
    }

    private void ZoomWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv || sv.Tag is not string which) return;
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        ZoomSet(which, ZoomGet(which) * (e.Delta > 0 ? 1.15 : 1 / 1.15));
        e.Handled = true;
    }

    private double ZoomGet(string which) => which == "1" ? _zoom1 : which == "2" ? _zoom2 : _zoomC;

    private void ZoomSet(string which, double value)
    {
        value = Math.Clamp(value, 0.5, 4);
        FrameworkElement? host = null;
        TextBlock? label = null;
        if (which == "1") { _zoom1 = value; host = ZoomHost1; label = TxtZoom1; }
        else if (which == "2") { _zoom2 = value; host = ZoomHost2; label = TxtZoom2; }
        else { _zoomC = value; host = LayerHost; label = TxtZoomC; }
        if (host != null) host.LayoutTransform = new ScaleTransform(value, value);
        if (label != null) label.Text = $"{value * 100:0}%";
    }

    private void ChkCapas_Changed(object sender, RoutedEventArgs e) => AplicarVisibilidadCapas();

    private void ChkMapa_Changed(object sender, RoutedEventArgs e)
    {
        if (ImgFusion == null || ChkMapa == null) return;
        ImgFusion.Visibility = ChkMapa.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AplicarVisibilidadCapas()
    {
        if (ChkCapas == null || ImgLayer1 == null) return;
        if (ChkCapas.IsChecked == true)
        {
            // Regenerar capas si no tienen imagen (ej. se marcó el check antes de cargar)
            try
            {
                if (ImgLayer1.Source == null && _huella1 != null)
                    ImgLayer1.Source = FingerprintVisualAnalyzer.ExtractLayer(_huella1, cyan: false);
                if (ImgLayer2.Source == null && _huella2 != null)
                    ImgLayer2.Source = FingerprintVisualAnalyzer.ExtractLayer(_huella2, cyan: true);
            } catch { }
        }
        var vis = ChkCapas.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ImgLayer1.Visibility = vis;
        ImgLayer2.Visibility = vis;
    }

    private void SldOpacidad1_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ImgLayer1 != null && SldOpacidad1 != null) ImgLayer1.Opacity = SldOpacidad1.Value;
    }

    private void SldOpacidad2_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ImgLayer2 != null && SldOpacidad2 != null) ImgLayer2.Opacity = SldOpacidad2.Value;
    }

    private void SldRot1_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Rot1 != null) Rot1.Angle = SldRot1.Value;
    }

    private void SldRot2_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Rot2 != null) Rot2.Angle = SldRot2.Value;
    }

    private void Layer_Down(object sender, MouseButtonEventArgs e)
    {
        if (ChkCapas.IsChecked != true) return;
        _dragTx = RadCapa2.IsChecked == true ? Tx2 : Tx1;
        _dragLast = e.GetPosition(LayerHost);
        LayerHost.CaptureMouse();
    }

    private void Layer_Move(object sender, MouseEventArgs e)
    {
        if (_dragTx == null || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(LayerHost);
        _dragTx.X += p.X - _dragLast.X;
        _dragTx.Y += p.Y - _dragLast.Y;
        _dragLast = p;
    }

    private void Layer_Up(object sender, MouseEventArgs e)
    {
        _dragTx = null;
        if (LayerHost.IsMouseCaptured) LayerHost.ReleaseMouseCapture();
    }

    private void BtnClear_Click(object sender, RoutedEventArgs e)
    {
        _huella1 = _huella2 = null;
        ImgHuella1.Source = ImgHuella2.Source = ImgFusion.Source = null;
        ImgLayer1.Source = ImgLayer2.Source = null;
        if (Tx1 != null) { Tx1.X = 0; Tx1.Y = 0; }
        if (Tx2 != null) { Tx2.X = 0; Tx2.Y = 0; }
        if (Rot1 != null) Rot1.Angle = 0;
        if (Rot2 != null) Rot2.Angle = 0;
        if (SldRot1 != null) SldRot1.Value = 0;
        if (SldRot2 != null) SldRot2.Value = 0;
        BadgePad1.Visibility = BadgePad2.Visibility = Visibility.Collapsed;
        ResultIcon.Text = "—";
        ResultIcon.Foreground = (System.Windows.Media.Brush)FindResource("TextTertiary");
        ResultText.Text = "Sin dictamen";
        ResultText.Foreground = (System.Windows.Media.Brush)FindResource("TextPrimary");
        ResultDetail.Text = "Cargue ambas huellas y pulse Comparar.";
        BtnCompare.IsEnabled = false;
        _zoom1 = _zoomC = _zoom2 = 1;
        if (ZoomHost1 != null) ZoomHost1.LayoutTransform = null;
        if (ZoomHost2 != null) ZoomHost2.LayoutTransform = null;
        if (LayerHost != null) LayerHost.LayoutTransform = null;
        if (TxtZoom1 != null) TxtZoom1.Text = "100%";
        if (TxtZoomC != null) TxtZoomC.Text = "100%";
        if (TxtZoom2 != null) TxtZoom2.Text = "100%";
    }

    private void MostrarDetalleVisual(bool matched, double score, double threshold, double overlapPct = 0)
    {
        var margen = score - threshold;
        var ratio = threshold <= 0 ? 0 : score / threshold;
        var escala = Math.Max(Math.Max(score, threshold) * 1.25, 1);

        string nivel, motivo;
        Color nivelColor, scoreColor;

        if (matched && margen >= threshold * 0.5)
        {
            nivel = "Identidad confirmada";
            motivo = "Similitud ampliamente superior al umbral de decisión.";
            nivelColor = scoreColor = Color.FromRgb(0x10, 0xB9, 0x81);
        }
        else if (matched)
        {
            nivel = "Identidad probable";
            motivo = "Similitud superior al umbral con margen reducido; se recomienda verificación adicional.";
            nivelColor = scoreColor = Color.FromRgb(0xF5, 0x9E, 0x0B);
        }
        else if (score >= threshold * 0.7)
        {
            nivel = "No concluyente";
            motivo = "Similitud próxima al umbral sin alcanzarlo; se recomienda recaptura.";
            nivelColor = Color.FromRgb(0xF5, 0x9E, 0x0B);
            scoreColor = Color.FromRgb(0xEF, 0x44, 0x44);
        }
        else
        {
            nivel = "Sin correspondencia";
            motivo = "Similitud insuficiente: distinto individuo, distinto dedo o captura deficiente.";
            nivelColor = scoreColor = Color.FromRgb(0xEF, 0x44, 0x44);
        }

        NivelBadge.Background = new SolidColorBrush(nivelColor);
        NivelBadgeText.Text = nivel;
        NivelMotivo.Text = motivo;
        ScoreValueText.Text = score.ToString("0.##");
        ThresholdValueText.Text = threshold.ToString("0.##");
        MargenText.Text = (margen >= 0 ? "+" : "") + margen.ToString("0.##");
        RatioText.Text = ratio.ToString("0.00") + "×";
        ConfianzaText.Text = matched ? (margen >= threshold * 0.5 ? "Alta" : "Media") : (score >= threshold * 0.7 ? "Baja" : "Muy baja");
        ScoreBarFill.Background = new SolidColorBrush(scoreColor);

        Dispatcher.BeginInvoke(() =>
        {
            var hostW = ScoreBarHost.ActualWidth;
            if (hostW <= 0) hostW = 220;
            ScoreBarFill.Width = Math.Max(4, hostW * Math.Clamp(score / escala, 0, 1));
            ThresholdBarFill.Width = Math.Max(4, hostW * Math.Clamp(threshold / escala, 0, 1));
        }, System.Windows.Threading.DispatcherPriority.Loaded);

        RazonesPanel.Children.Clear();
        RazonesPanel.Children.Add(CrearRazonChip(
            matched
                ? $"Puntuación {score:0.##} sobre umbral {threshold:0.##} (margen {margen:+0.##;-0.##})."
                : $"Puntuación {score:0.##} bajo umbral {threshold:0.##} (déficit {Math.Abs(margen):0.##}).",
            matched));
        RazonesPanel.Children.Add(CrearRazonChip(
            $"Superposición dactilar del {overlapPct:0}% entre ambas muestras.",
            overlapPct >= 25));
    }

    private static Border CrearRazonChip(string texto, bool positivo)
    {
        var color = positivo ? Color.FromRgb(0x10, 0xB9, 0x81) : Color.FromRgb(0xEF, 0x44, 0x44);
        return new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 5),
            Background = new SolidColorBrush(Color.FromArgb(0x18, color.R, color.G, color.B)),
            Child = new TextBlock
            {
                Text = texto,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = new SolidColorBrush(color)
            }
        };
    }
}

internal sealed record FusionResult(BitmapImage Image, double OverlapPct);

internal static class FingerprintVisualAnalyzer
{
    public static BitmapImage ExtractLayer(byte[] png, bool cyan)
    {
        using var gray = Cv2.ImDecode(png, ImreadModes.Grayscale);
        if (gray.Empty()) return new BitmapImage();

        using var blur = new Mat();
        Cv2.GaussianBlur(gray, blur, new OpenCvSharp.Size(5, 5), 0);
        using var bin = new Mat();
        Cv2.Threshold(blur, bin, 0, 255, ThresholdTypes.BinaryInv | ThresholdTypes.Otsu);

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(9, 9));
        using var mask = new Mat();
        Cv2.MorphologyEx(bin, mask, MorphTypes.Close, kernel, iterations: 2);
        Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        mask.SetTo(0);
        if (contours.Length > 0)
        {
            var best = 0;
            double area = 0;
            for (int i = 0; i < contours.Length; i++)
            {
                var a = Cv2.ContourArea(contours[i]);
                if (a > area) { area = a; best = i; }
            }
            Cv2.DrawContours(mask, contours, best, Scalar.White, -1);
        }

        using var bgra = new Mat(gray.Size(), MatType.CV_8UC4);
        // Magenta (huella 1) + verde (huella 2): máximo contraste, daltónicos-friendly,
        // y al superponerse suman a blanco en las crestas en común.
        byte b = cyan ? (byte)0 : (byte)255;
        byte g = cyan ? (byte)255 : (byte)0;
        byte r = cyan ? (byte)0 : (byte)255;
        for (int y = 0; y < gray.Rows; y++)
        {
            for (int x = 0; x < gray.Cols; x++)
            {
                if (mask.At<byte>(y, x) == 0)
                {
                    bgra.Set(y, x, new Vec4b(0, 0, 0, 0));
                    continue;
                }
                var intensity = gray.At<byte>(y, x);
                var alpha = (byte)Math.Clamp(255 - intensity, 0, 220);
                bgra.Set(y, x, new Vec4b(b, g, r, alpha));
            }
        }
        return ToBitmap(bgra);
    }

    public static FusionResult BuildFusion(byte[] png1, byte[] png2)
    {
        using var g1 = ToGray(png1);
        using var g2raw = ToGray(png2);
        using var g2 = new Mat();
        Cv2.Resize(g2raw, g2, g1.Size());

        using var t1 = new Mat();
        using var t2 = new Mat();
        g1.ConvertTo(t1, MatType.CV_32F);
        g2.ConvertTo(t2, MatType.CV_32F);
        Cv2.Normalize(t1, t1, 0, 1, NormTypes.MinMax);
        Cv2.Normalize(t2, t2, 0, 1, NormTypes.MinMax);

        using var warp = Mat.Eye(2, 3, MatType.CV_32FC1).ToMat();
        using var aligned = new Mat();
        try
        {
            Cv2.FindTransformECC(t1, t2, warp, MotionTypes.Euclidean,
                new TermCriteria(CriteriaTypes.Count | CriteriaTypes.Eps, 50, 1e-4));
            Cv2.WarpAffine(g2, aligned, warp, g1.Size(), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.Black);
        }
        catch
        {
            g2.CopyTo(aligned);
        }

        using var b1 = new Mat();
        using var b2 = new Mat();
        Cv2.AdaptiveThreshold(g1, b1, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.BinaryInv, 21, 8);
        Cv2.AdaptiveThreshold(aligned, b2, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.BinaryInv, 21, 8);
        using var both = new Mat();
        using var either = new Mat();
        Cv2.BitwiseAnd(b1, b2, both);
        Cv2.BitwiseOr(b1, b2, either);
        var orN = Cv2.CountNonZero(either);
        var andN = Cv2.CountNonZero(both);
        var pct = orN == 0 ? 0 : 100.0 * andN / orN;

        using var color = new Mat();
        Cv2.CvtColor(g1, color, ColorConversionCodes.GRAY2BGR);
        for (int y = 0; y < g1.Rows; y++)
        {
            for (int x = 0; x < g1.Cols; x++)
            {
                var vb = both.At<byte>(y, x);
                var v1 = b1.At<byte>(y, x);
                var v2 = b2.At<byte>(y, x);
                if (vb > 0)
                    color.Set(y, x, new Vec3b(245, 245, 245));
                else if (v1 > 0)
                    color.Set(y, x, new Vec3b(40, 40, 230));
                else if (v2 > 0)
                    color.Set(y, x, new Vec3b(220, 180, 40));
            }
        }

        return new FusionResult(ToBitmap(color), pct);
    }

    private static Mat ToGray(byte[] png)
    {
        var decoded = Cv2.ImDecode(png, ImreadModes.Grayscale);
        var scale = 320.0 / Math.Max(decoded.Width, decoded.Height);
        if (scale >= 1) return decoded;
        var small = new Mat();
        Cv2.Resize(decoded, small, new OpenCvSharp.Size((int)(decoded.Width * scale), (int)(decoded.Height * scale)));
        decoded.Dispose();
        return small;
    }

    private static BitmapImage ToBitmap(Mat mat)
    {
        Cv2.ImEncode(".png", mat, out var buf);
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.StreamSource = new MemoryStream(buf);
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.EndInit();
        bi.Freeze();
        return bi;
    }
}
