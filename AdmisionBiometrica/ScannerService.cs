using System;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using System.Windows;

namespace AdmisionBiometrica;

/// <summary>
/// </summary>
public class ScannerService : IDisposable
{
    private IntPtr _deviceHandle = IntPtr.Zero;
    private volatile bool _disposed = false;
    private readonly object _deviceLock = new();

    private const string DLL = "ftrScanAPI.dll";

    [DllImport(DLL, CallingConvention = CallingConvention.StdCall)]
    private static extern IntPtr ftrScanOpenDevice();

    [DllImport(DLL, CallingConvention = CallingConvention.StdCall)]
    private static extern void ftrScanCloseDevice(IntPtr handle);

    [DllImport(DLL, CallingConvention = CallingConvention.StdCall)]
    private static extern int ftrScanGetImageSize(IntPtr handle, ref FTRSCAN_IMAGE_SIZE pImageSize);

    [DllImport(DLL, CallingConvention = CallingConvention.StdCall)]
    private static extern int ftrScanGetImage(IntPtr handle, int nDose, IntPtr pBuffer);

    [DllImport(DLL, CallingConvention = CallingConvention.StdCall)]
    private static extern int ftrScanGetFrame(IntPtr handle, IntPtr pBuffer, IntPtr frameParameters);

    [DllImport(DLL, CallingConvention = CallingConvention.StdCall)]
    private static extern int ftrScanGetDeviceInfo(IntPtr handle, ref FTRSCAN_DEVICE_INFO pDeviceInfo);

    [DllImport(DLL, CallingConvention = CallingConvention.StdCall)]
    // ftrScanAPI.h: el segundo argumento es obligatorio en la firma; NULL omite los parámetros del frame.
    // https://raw.githubusercontent.com/erikssm/futronics-fingerprint-reader/master/ftrScanAPI.h
    private static extern int ftrScanIsFingerPresent(IntPtr handle, IntPtr frameParameters);

    [DllImport(DLL, CallingConvention = CallingConvention.StdCall)]
    private static extern int ftrScanGetLastError();

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FTRSCAN_DEVICE_INFO
    {
        public uint dwStructSize;
        public byte byDeviceCompatibility;
        public ushort wPixelSizeX;
        public ushort wPixelSizeY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FTRSCAN_IMAGE_SIZE
    {
        public int nWidth;
        public int nHeight;
        public int nImageSize;
    }

    public bool IsOpen => _deviceHandle != IntPtr.Zero;

    public int ImageWidth { get; private set; }
    public int ImageHeight { get; private set; }
    public int ImageSize { get; private set; }
    public int LastErrorCode { get; private set; }

    /// <summary>
    /// Devuelve true si hay un dedo sobre el scanner.
    /// </summary>
    public bool IsFingerOn()
    {
        lock (_deviceLock)
        {
            if (!IsOpen) return false;
            return ftrScanIsFingerPresent(_deviceHandle, IntPtr.Zero) != 0;
        }
    }

    /// <summary>
    /// Abre el dispositivo, captura una imagen y lo cierra.
    /// Todo en el mismo hilo. Devuelve bytes PNG.
    /// </summary>
    public byte[]? CaptureOnce()
    {
        lock (_deviceLock) return CaptureOnceCore();
    }

    private byte[]? CaptureOnceCore()
    {
        // Cerrar si quedó abierto de antes
        Close();

        _deviceHandle = ftrScanOpenDevice();
        if (_deviceHandle == IntPtr.Zero)
        {
            LastErrorCode = ftrScanGetLastError();
            return null;
        }

        // Pequeña pausa para que el dispositivo se inicialice
        System.Threading.Thread.Sleep(200);

        var info = new FTRSCAN_DEVICE_INFO { dwStructSize = (uint)Marshal.SizeOf<FTRSCAN_DEVICE_INFO>() };
        ftrScanGetDeviceInfo(_deviceHandle, ref info);

        var imgSize = new FTRSCAN_IMAGE_SIZE();
        int sizeResult = ftrScanGetImageSize(_deviceHandle, ref imgSize);
        if (sizeResult == 0)
        {
            LastErrorCode = ftrScanGetLastError();
            Close();
            return null;
        }

        int width = imgSize.nWidth;
        int height = imgSize.nHeight;
        int bufSize = imgSize.nImageSize > 0 ? imgSize.nImageSize : width * height;

        IntPtr buffer = Marshal.AllocHGlobal(bufSize);
        byte[]? result = null;

        try
        {
            int captureResult = ftrScanGetImage(_deviceHandle, 1, buffer);
            if (captureResult == 0)
            {
                LastErrorCode = ftrScanGetLastError();
                return null;
            }

            // Futronic entrega fondo negro (0) y crestas blancas — invertir a estándar fondo blanco (ISO 19794-4 / SourceAFIS)
            for (int i = 0; i < bufSize; i++)
            {
                byte v = Marshal.ReadByte(buffer, i);
                Marshal.WriteByte(buffer, i, (byte)(255 - v));
            }

            var bitmap = BitmapSource.Create(
                width, height,
                96, 96,
                System.Windows.Media.PixelFormats.Gray8,
                null,
                buffer,
                bufSize,
                width
            );
            bitmap.Freeze();

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new System.IO.MemoryStream();
            encoder.Save(stream);
            result = stream.ToArray();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Close();
        }

        return result;
    }

    public void Close()
    {
        lock (_deviceLock)
        {
            if (_deviceHandle != IntPtr.Zero)
            {
                ftrScanCloseDevice(_deviceHandle);
                _deviceHandle = IntPtr.Zero;
            }
        }
    }

    /// <summary>Detecta contactos y verifica una cola acotada de capturas en orden.</summary>
    public void CaptureContinuously(CancellationToken token, Func<bool> canCapture,
        Func<byte[], Task> onCapture, Action<string> onError, Func<bool>? canProcess = null,
        Action<bool>? onPresenceSample = null)
    {
        var gate = new FingerCaptureGate();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Task? processing = null;
        var pending = new System.Collections.Generic.Queue<byte[]>();
        const int maxPending = 3;
        bool queueNotice = false;
        string lastError = "";
        IntPtr frameBuffer = IntPtr.Zero;
        int frameWidth = 0, frameHeight = 0, frameSize = 0;
        try
        {
            while (!token.IsCancellationRequested && !_disposed)
            {
                byte[]? image = null;
                try
                {
                    lock (_deviceLock)
                    {
                        if (token.IsCancellationRequested || _disposed) break;
                        if (!IsOpen)
                        {
                            if (frameBuffer != IntPtr.Zero) { Marshal.FreeHGlobal(frameBuffer); frameBuffer = IntPtr.Zero; }
                            _deviceHandle = ftrScanOpenDevice();
                            if (IsOpen)
                            {
                                token.WaitHandle.WaitOne(200);
                                var size = new FTRSCAN_IMAGE_SIZE();
                                if (ftrScanGetImageSize(_deviceHandle, ref size) == 0)
                                    throw new InvalidOperationException("No se pudo consultar el tamaño de imagen del lector.");
                                frameWidth = size.nWidth; frameHeight = size.nHeight;
                                frameSize = Math.Max(size.nImageSize, checked(frameWidth * frameHeight));
                                if (frameWidth <= 0 || frameHeight <= 0 || frameSize > 8 * 1024 * 1024)
                                    throw new InvalidOperationException("El lector devolvió dimensiones de imagen inválidas.");
                                frameBuffer = Marshal.AllocHGlobal(frameSize);
                                gate = new FingerCaptureGate();
                            }
                        }
                        if (!IsOpen) throw new InvalidOperationException("Lector no disponible. Revise su conexión USB.");
                        bool ready = pending.Count < maxPending && canCapture();
                        // GetFrame valida un frame real. GetImage puede devolver la superficie vacía.
                        // Se conserva el mismo handle durante presencia, captura y retirada.
                        int frameResult = ftrScanGetFrame(_deviceHandle, frameBuffer, IntPtr.Zero);
                        if (frameResult == 0)
                        {
                            LastErrorCode = ftrScanGetLastError();
                            if (LastErrorCode == 4306) // FTR_ERROR_EMPTY_FRAME: no hay dedo.
                            {
                                onPresenceSample?.Invoke(false);
                                gate.Observe(false, clock.ElapsedMilliseconds, ready);
                            }
                            else if (LastErrorCode != 0x20000001 && LastErrorCode != 0x20000002)
                                throw new InvalidOperationException($"Error del lector: {LastErrorCode}. Revise su conexión.");
                        }
                        else
                        {
                            onPresenceSample?.Invoke(true);
                            if (gate.Observe(true, clock.ElapsedMilliseconds, ready))
                            {
                                var pixels = new byte[frameSize];
                                Marshal.Copy(frameBuffer, pixels, 0, frameSize);
                                for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)(255 - pixels[i]);
                                var bitmap = BitmapSource.Create(frameWidth, frameHeight, 96, 96,
                                    System.Windows.Media.PixelFormats.Gray8, null, pixels, frameWidth);
                                bitmap.Freeze();
                                var encoder = new PngBitmapEncoder();
                                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                                using var output = new System.IO.MemoryStream();
                                encoder.Save(output);
                                image = output.ToArray();
                            }
                        }
                    }
                    if (image != null && !token.IsCancellationRequested) pending.Enqueue(image);
                    if (processing?.IsFaulted == true)
                    {
                        var message = processing.Exception?.GetBaseException().Message ?? "Error de lectura.";
                        if (message != lastError) { lastError = message; onError(message); }
                        processing = null;
                    }
                    if (processing?.IsCompleted == true) processing = null;
                    if (processing == null && pending.Count > 0 && canCapture() && (canProcess?.Invoke() ?? true)
                        && !token.IsCancellationRequested)
                        processing = onCapture(pending.Dequeue());
                    if (pending.Count == maxPending && !queueNotice)
                    {
                        queueNotice = true;
                        onError("Hay tres capturas pendientes. Espere el resultado antes de colocar otra huella.");
                    }
                    else if (pending.Count < maxPending) queueNotice = false;
                    token.WaitHandle.WaitOne(75);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Close();
                    if (!token.IsCancellationRequested && lastError != ex.Message)
                    {
                        lastError = ex.Message;
                        onError("Lector automático: " + ex.Message);
                    }
                    token.WaitHandle.WaitOne(1500);
                }
            }
        }
        finally
        {
            Close();
            if (frameBuffer != IntPtr.Zero) Marshal.FreeHGlobal(frameBuffer);
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            Close();
        }
        GC.SuppressFinalize(this);
    }
}
