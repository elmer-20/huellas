using System;
using System.IO;
using SourceAFIS;

namespace AdmisionBiometrica.Services;

/// <summary>Matcher offline igual que backend (SourceAFIS) — no necesita servidor.</summary>
public static class LocalMatcherService
{
    public static FingerprintTemplate Extract(byte[] pngOrJpg)
    {
        var img = new FingerprintImage(pngOrJpg);
        var tpl = new FingerprintTemplate(img);
        return tpl;
    }

    public static double Match(FingerprintTemplate probe, FingerprintTemplate candidate)
    {
        var matcher = new FingerprintMatcher(probe);
        return matcher.Match(candidate);
    }

    public static string ToBase64(FingerprintTemplate tpl) => Convert.ToBase64String(tpl.ToByteArray());
    public static FingerprintTemplate FromBase64(string b64) => new FingerprintTemplate(Convert.FromBase64String(b64));

    public static string ComputeFirma(string templateB64)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(templateB64));
        return Convert.ToBase64String(hash);
    }
}
