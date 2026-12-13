using System;
using System.Security.Cryptography;
using System.Text;

namespace AdmisionBiometrica.Services;

public static class LocalCrypto
{
    private static readonly Lazy<byte[]> Key = new(DesktopStorage.LoadEncryptionKey);

    public static string Encrypt(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return plain;
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plainBytes = Encoding.UTF8.GetBytes(plain);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(Key.Value, 16);
        aes.Encrypt(nonce, plainBytes, cipher, tag);
        var combined = new byte[nonce.Length + tag.Length + cipher.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, combined, nonce.Length, tag.Length);
        Buffer.BlockCopy(cipher, 0, combined, nonce.Length + tag.Length, cipher.Length);
        return Convert.ToBase64String(combined);
    }

    public static string Decrypt(string b64)
    {
        if (string.IsNullOrEmpty(b64)) return b64;
        try
        {
            var combined = Convert.FromBase64String(b64);
            if (combined.Length < 28) return b64;
            var nonce = new byte[12]; var tag = new byte[16];
            Buffer.BlockCopy(combined, 0, nonce, 0, 12);
            Buffer.BlockCopy(combined, 12, tag, 0, 16);
            var cipher = new byte[combined.Length - 28];
            Buffer.BlockCopy(combined, 28, cipher, 0, cipher.Length);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(Key.Value, 16);
            aes.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        } catch { return b64; }
    }

    public static byte[] EncryptBytes(byte[] plain)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(Key.Value, 16);
        aes.Encrypt(nonce, plain, cipher, tag);
        var combined = new byte[12 + 16 + cipher.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, 12);
        Buffer.BlockCopy(tag, 0, combined, 12, 16);
        Buffer.BlockCopy(cipher, 0, combined, 28, cipher.Length);
        return combined;
    }

    public static byte[] DecryptBytes(byte[] combined)
    {
        if (combined == null || combined.Length < 28) return combined ?? [];
        // Legacy en claro: PNG/JPG/BMP magic → devolver tal cual para migrar
        if (combined.Length > 8 && combined[0] == 0x89 && combined[1] == 0x50) return combined;
        if (combined.Length > 2 && combined[0] == 0xFF && combined[1] == 0xD8) return combined;
        if (combined.Length > 2 && combined[0] == 0x42 && combined[1] == 0x4D) return combined;
        var nonce = new byte[12]; var tag = new byte[16];
        Buffer.BlockCopy(combined, 0, nonce, 0, 12);
        Buffer.BlockCopy(combined, 12, tag, 0, 16);
        var cipher = new byte[combined.Length - 28];
        Buffer.BlockCopy(combined, 28, cipher, 0, cipher.Length);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(Key.Value, 16);
        aes.Decrypt(nonce, cipher, tag, plain);
        return plain;
    }

    public static async Task WriteEncryptedAsync(string path, byte[] plain)
    {
        var enc = EncryptBytes(plain);
        await System.IO.File.WriteAllBytesAsync(path, enc);
    }

    public static async Task<byte[]> ReadDecryptedAsync(string path)
    {
        var combined = await System.IO.File.ReadAllBytesAsync(path);
        return DecryptBytes(combined);
    }

    public static bool IsEncryptedFile(byte[] data)
    {
        if (data == null || data.Length < 28) return false;
        if (data.Length > 8 && data[0] == 0x89 && data[1] == 0x50) return false;
        if (data.Length > 2 && data[0] == 0xFF && data[1] == 0xD8) return false;
        if (data.Length > 2 && data[0] == 0x42 && data[1] == 0x4D) return false;
        return true;
    }

    public static async Task<(int total, int cifrados)> EncryptExistingPngCacheAsync()
    {
        int total = 0, cifrados = 0;
        try
        {
            var dir = DesktopStorage.FingerprintCache;
            if (!System.IO.Directory.Exists(dir)) return (0, 0);
            foreach (var f in System.IO.Directory.GetFiles(dir, "*.png"))
            {
                total++;
                try
                {
                    var raw = await System.IO.File.ReadAllBytesAsync(f);
                    if (IsEncryptedFile(raw)) continue;
                    await WriteEncryptedAsync(f, raw);
                    cifrados++;
                } catch { }
            }
        } catch { }
        return (total, cifrados);
    }
}
