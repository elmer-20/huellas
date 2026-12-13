using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AdmisionBiometrica.Services;

internal static class DesktopStorage
{
    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AdmisionBiometrica");
    private static readonly string ApiUrl = BackendService.ResolveApiUrl();
    private static readonly string? LegacyKey = new Uri(ApiUrl).IsLoopback
        ? Environment.GetEnvironmentVariable("BIOMETRIC_DESKTOP_API_KEY")?.Trim()
        : null;
    private static readonly string ServerId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ApiUrl)));

    internal static string ProfileDirectory => string.IsNullOrEmpty(LegacyKey)
        ? Path.Combine(Root, "servidores", ServerId)
        : Root;
    internal static string FingerprintCache => Path.Combine(ProfileDirectory, "png_cache");
    internal static string TenantKey => string.IsNullOrEmpty(LegacyKey) ? ServerId : LegacyKey;

    internal static string PhotoPrivateKeyPath(string account)
    {
        var accountId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account.Trim().ToLowerInvariant())));
        var directory = Path.Combine(ProfileDirectory, "photo-keys");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, accountId + ".dpapi");
    }

    internal static void SaveProtectedPhotoPrivateKey(string account, byte[] privateKey)
    {
        var protectedKey = ProtectedData.Protect(privateKey, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(PhotoPrivateKeyPath(account), protectedKey);
    }

    internal static byte[] LoadProtectedPhotoPrivateKey(string account)
    {
        var path = PhotoPrivateKeyPath(account);
        return ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
    }

    internal static byte[] LoadEncryptionKey()
    {
        if (!string.IsNullOrEmpty(LegacyKey))
            return SHA256.HashData(Encoding.UTF8.GetBytes("AdmisionBiometrica:local:v1:" + LegacyKey));

        Directory.CreateDirectory(ProfileDirectory);
        var path = Path.Combine(ProfileDirectory, "clave-local.dpapi");
        if (!File.Exists(path))
        {
            var temporary = Path.Combine(ProfileDirectory, Guid.NewGuid() + ".tmp");
            var key = RandomNumberGenerator.GetBytes(32);
            try
            {
                File.WriteAllBytes(temporary, ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
                try { File.Move(temporary, path); }
                catch (IOException) when (File.Exists(path)) { }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                File.Delete(temporary);
            }
        }
        return ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
    }
}
