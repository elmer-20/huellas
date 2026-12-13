namespace AdmisionBiometrica;

/// <summary>Una lectura por contacto; vuelve a armarse tras retirar el dedo de forma estable.</summary>
public sealed class FingerCaptureGate
{
    private bool _armed;
    private long? _absentSince;
    private long? _presentSince;
    private const long ReleaseMilliseconds = 75;

    public bool Observe(bool present, long milliseconds, bool allowCapture)
    {
        if (!present)
        {
            _presentSince = null;
            _absentSince ??= milliseconds;
            if (milliseconds - _absentSince >= ReleaseMilliseconds) _armed = true;
            return false;
        }
        // Un solo muestreo de retirada también puede separar dos contactos rápidos.
        if (_absentSince.HasValue && milliseconds - _absentSince.Value >= ReleaseMilliseconds) _armed = true;
        _absentSince = null;
        _presentSince ??= milliseconds;
        if (milliseconds - _presentSince.Value < 75) return false;
        if (!_armed || !allowCapture) return false;
        _armed = false;
        return true;
    }
}
