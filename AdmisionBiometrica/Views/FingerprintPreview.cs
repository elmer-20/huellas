using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AdmisionBiometrica.Views;

internal static class FingerprintPreview
{
    internal static BitmapSource ForExamCapture(BitmapSource source)
    {
        // El modo continuo satura el fondo a blanco. Para la vista, acercarlo
        // al gris claro de inscripción sin cambiar la captura usada como evidencia.
        var gray = new FormatConvertedBitmap(source, PixelFormats.Gray8, null, 0);
        int stride = gray.PixelWidth;
        var pixels = new byte[stride * gray.PixelHeight];
        gray.CopyPixels(pixels, stride, 0);
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)((pixels[i] * 242 + 127) / 255);

        var preview = BitmapSource.Create(gray.PixelWidth, gray.PixelHeight, gray.DpiX, gray.DpiY,
            PixelFormats.Gray8, null, pixels, stride);
        preview.Freeze();
        return preview;
    }
}
