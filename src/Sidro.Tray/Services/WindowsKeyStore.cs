using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Sidro.Tray.Services;

/// <summary>
/// Persists the local API key encrypted with Windows DPAPI (CurrentUser scope) per Sidro v3 spec.
/// </summary>
public static class WindowsKeyStore
{
    public static string LoadOrCreateProtectedLocalKey(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        var dpapiPath = Path.Combine(dataDirectory, "local.key.dpapi");

        if (File.Exists(dpapiPath))
        {
            try
            {
                var protectedBytes = File.ReadAllBytes(dpapiPath);
                var plainBytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
                var existing = Encoding.UTF8.GetString(plainBytes).Trim();
                if (existing.Length >= 32)
                    return existing;
            }
            catch
            {
                // Re-generate if corrupted or moved from another Windows user profile
            }
        }

        var key = "sidro_local_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(dpapiPath, encrypted);
        return key;
    }
}
