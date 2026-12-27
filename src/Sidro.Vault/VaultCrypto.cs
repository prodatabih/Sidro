using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NSec.Cryptography;

namespace Sidro.Vault;

/// <summary>
/// Standard cryptography for Sidro Vault (Sef):
/// - KDF: Argon2id (libsodium via NSec.Cryptography), default 64 MiB, 3 passes, 1 thread, 32-byte KEK
/// - AEAD: AES-256-GCM (System.Security.Cryptography.AesGcm), 12-byte random nonce, 16-byte tag
/// - Binary format matches WebCrypto SubtleCrypto exactly: Base64(ciphertext || tag)
/// </summary>
public static class VaultCrypto
{
    public const int KeySizeBytes = 32;
    public const int SaltSizeBytes = 16;
    public const int NonceSizeBytes = 12;
    public const int TagSizeBytes = 16;

    public const string WrapVkPasswordAad = "sidro:vault:vk:password";
    public const string WrapVkRecoveryAad = "sidro:vault:vk:recovery";

    private static readonly JsonSerializerOptions PayloadJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static byte[] GenerateRandomBytes(int length)
    {
        var bytes = new byte[length];
        RandomNumberGenerator.Fill(bytes);
        return bytes;
    }

    /// <summary>
    /// Derives a 32-byte Key Encryption Key (KEK) from master password (UTF-8) and salt using Argon2id.
    /// VaultKdfParams.M is specified in KiB (65536 = 64 MiB).
    /// Matches standard RFC 9106 / WebCrypto hash-wasm UTF-8 Argon2id byte-for-byte.
    /// </summary>
    public static byte[] DeriveKek(string masterPassword, byte[] salt, VaultKdfParams? kdfParams = null)
    {
        if (string.IsNullOrEmpty(masterPassword))
            throw new ArgumentException("Master lozinka ne može biti prazna.", nameof(masterPassword));
        if (salt is null || salt.Length != SaltSizeBytes)
            throw new ArgumentException($"Salt mora imati tačno {SaltSizeBytes} bajtova.", nameof(salt));

        var algorithm = CreateArgon2id(kdfParams);
        var passwordUtf8 = Encoding.UTF8.GetBytes(masterPassword);
        try
        {
            return algorithm.DeriveBytes(passwordUtf8, salt, KeySizeBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordUtf8);
        }
    }

    /// <summary>
    /// Legacy KDF helper matching NSec.Cryptography's string overload (UTF-16LE bytes).
    /// Kept strictly for backwards-compatible unlocking of existing desktop vaults.
    /// </summary>
    public static byte[] DeriveKekLegacyUtf16Le(string masterPassword, byte[] salt, VaultKdfParams? kdfParams = null)
    {
        if (string.IsNullOrEmpty(masterPassword))
            throw new ArgumentException("Master lozinka ne može biti prazna.", nameof(masterPassword));
        if (salt is null || salt.Length != SaltSizeBytes)
            throw new ArgumentException($"Salt mora imati tačno {SaltSizeBytes} bajtova.", nameof(salt));

        var algorithm = CreateArgon2id(kdfParams);
        return algorithm.DeriveBytes(masterPassword, salt, KeySizeBytes);
    }

    /// <summary>
    /// Unwraps VK using the master password, trying standard UTF-8 first and transparently
    /// falling back to legacy UTF-16LE for vaults created before UTF-8 normalization.
    /// </summary>
    public static byte[] UnwrapKeyWithPassword(
        string masterPassword,
        byte[] salt,
        string wrappedBase64,
        VaultKdfParams? kdfParams = null)
    {
        byte[]? kekUtf8 = null;
        try
        {
            kekUtf8 = DeriveKek(masterPassword, salt, kdfParams);
            return UnwrapKey(kekUtf8, wrappedBase64, WrapVkPasswordAad);
        }
        catch (CryptographicException)
        {
            byte[]? kekLegacy = null;
            try
            {
                kekLegacy = DeriveKekLegacyUtf16Le(masterPassword, salt, kdfParams);
                return UnwrapKey(kekLegacy, wrappedBase64, WrapVkPasswordAad);
            }
            finally
            {
                if (kekLegacy != null) CryptographicOperations.ZeroMemory(kekLegacy);
            }
        }
        finally
        {
            if (kekUtf8 != null) CryptographicOperations.ZeroMemory(kekUtf8);
        }
    }

    private static PasswordBasedKeyDerivationAlgorithm CreateArgon2id(VaultKdfParams? kdfParams)
    {
        var p = kdfParams ?? new VaultKdfParams();
        // NSec Argon2Parameters.MemorySize is in KiB (65536 KiB = 64 MiB).
        var parameters = new Argon2Parameters
        {
            DegreeOfParallelism = Math.Max(1, p.P),
            MemorySize = Math.Max(8, p.M),
            NumberOfPasses = Math.Max(1, p.T)
        };

        return PasswordBasedKeyDerivationAlgorithm.Argon2id(parameters);
    }

    public static VaultKdfParams ParseKdfParams(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<VaultKdfParams>(json) ?? new VaultKdfParams();
        }
        catch
        {
            return new VaultKdfParams();
        }
    }

    public static string SerializeKdfParams(VaultKdfParams kdfParams) =>
        JsonSerializer.Serialize(kdfParams);

    /// <summary>
    /// Wraps a 32-byte key (VK) using AES-256-GCM with a random 12-byte nonce.
    /// Output format: Base64(nonce(12) || ciphertext(32) || tag(16)).
    /// </summary>
    public static string WrapKey(byte[] wrappingKey, byte[] targetKey, string aad)
    {
        ValidateKey(wrappingKey, nameof(wrappingKey));
        ValidateKey(targetKey, nameof(targetKey));

        var nonce = GenerateRandomBytes(NonceSizeBytes);
        var ciphertext = new byte[targetKey.Length];
        var tag = new byte[TagSizeBytes];
        var aadBytes = Encoding.UTF8.GetBytes(aad);

        using (var aes = new AesGcm(wrappingKey, TagSizeBytes))
        {
            aes.Encrypt(nonce, targetKey, ciphertext, tag, aadBytes);
        }

        var combined = new byte[NonceSizeBytes + ciphertext.Length + TagSizeBytes];
        Buffer.BlockCopy(nonce, 0, combined, 0, NonceSizeBytes);
        Buffer.BlockCopy(ciphertext, 0, combined, NonceSizeBytes, ciphertext.Length);
        Buffer.BlockCopy(tag, 0, combined, NonceSizeBytes + ciphertext.Length, TagSizeBytes);
        return Convert.ToBase64String(combined);
    }

    /// <summary>
    /// Unwraps a 32-byte key (VK) from Base64(nonce(12) || ciphertext(32) || tag(16)).
    /// Throws CryptographicException if the wrapping key (password or RK) is wrong or tampered.
    /// </summary>
    public static byte[] UnwrapKey(byte[] wrappingKey, string wrappedBase64, string aad)
    {
        ValidateKey(wrappingKey, nameof(wrappingKey));

        var combined = Convert.FromBase64String(wrappedBase64);
        if (combined.Length != NonceSizeBytes + KeySizeBytes + TagSizeBytes)
            throw new CryptographicException("Neispravan format omotanog ključa.");

        var nonce = combined.AsSpan(0, NonceSizeBytes);
        var ciphertext = combined.AsSpan(NonceSizeBytes, KeySizeBytes);
        var tag = combined.AsSpan(NonceSizeBytes + KeySizeBytes, TagSizeBytes);
        var aadBytes = Encoding.UTF8.GetBytes(aad);
        var plaintext = new byte[KeySizeBytes];

        using var aes = new AesGcm(wrappingKey, TagSizeBytes);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, aadBytes);
        return plaintext;
    }

    /// <summary>
    /// Encrypts a VaultPayload with VK using AES-256-GCM.
    /// AAD = UTF8(itemId + "|" + keyVersion).
    /// PayloadEncryptedBase64 = Base64(ciphertext || tag) — identical to WebCrypto SubtleCrypto.
    /// </summary>
    public static (string PayloadEncryptedBase64, string NonceBase64) EncryptItem(
        byte[] vaultKey,
        string itemId,
        int keyVersion,
        VaultPayload payload)
    {
        ValidateKey(vaultKey, nameof(vaultKey));
        if (string.IsNullOrWhiteSpace(itemId))
            throw new ArgumentException("ID zapisa je obavezan.", nameof(itemId));

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(payload, PayloadJsonOptions);
        var nonce = GenerateRandomBytes(NonceSizeBytes);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSizeBytes];
        var aadBytes = BuildItemAad(itemId, keyVersion);

        try
        {
            using var aes = new AesGcm(vaultKey, TagSizeBytes);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, aadBytes);

            var combined = new byte[ciphertext.Length + TagSizeBytes];
            Buffer.BlockCopy(ciphertext, 0, combined, 0, ciphertext.Length);
            Buffer.BlockCopy(tag, 0, combined, ciphertext.Length, TagSizeBytes);

            return (Convert.ToBase64String(combined), Convert.ToBase64String(nonce));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// Decrypts Base64(ciphertext || tag) produced by .NET or browser WebCrypto SubtleCrypto.
    /// </summary>
    public static VaultPayload DecryptItem(
        byte[] vaultKey,
        string itemId,
        int keyVersion,
        string payloadEncryptedBase64,
        string nonceBase64)
    {
        ValidateKey(vaultKey, nameof(vaultKey));

        var combined = Convert.FromBase64String(payloadEncryptedBase64);
        var nonce = Convert.FromBase64String(nonceBase64);

        if (nonce.Length != NonceSizeBytes)
            throw new CryptographicException("Neispravna dužina nonce-a.");
        if (combined.Length < TagSizeBytes)
            throw new CryptographicException("Šifrat je prekratak.");

        var cipherLen = combined.Length - TagSizeBytes;
        var ciphertext = combined.AsSpan(0, cipherLen);
        var tag = combined.AsSpan(cipherLen, TagSizeBytes);
        var aadBytes = BuildItemAad(itemId, keyVersion);
        var plaintext = new byte[cipherLen];

        try
        {
            using var aes = new AesGcm(vaultKey, TagSizeBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aadBytes);

            var payload = JsonSerializer.Deserialize<VaultPayload>(plaintext, PayloadJsonOptions)
                          ?? throw new CryptographicException("Dešifrovani sadržaj je prazan.");
            return payload;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static byte[] BuildItemAad(string itemId, int keyVersion) =>
        Encoding.UTF8.GetBytes($"{itemId}|{keyVersion}");

    /// <summary>
    /// Formats a 32-byte Recovery Key (RK) into printable 4-character hex groups: XXXX-XXXX-...
    /// </summary>
    public static string FormatRecoveryKey(byte[] recoveryKey)
    {
        ValidateKey(recoveryKey, nameof(recoveryKey));
        var hex = Convert.ToHexString(recoveryKey); // 64 uppercase hex chars
        var sb = new StringBuilder(64 + 15);
        for (var i = 0; i < hex.Length; i += 4)
        {
            if (i > 0) sb.Append('-');
            sb.Append(hex, i, 4);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Parses a printable Recovery Key (ignores dashes, spaces, newlines, case).
    /// </summary>
    public static byte[] ParseRecoveryKey(string formatted)
    {
        if (string.IsNullOrWhiteSpace(formatted))
            throw new FormatException("Ključ za oporavak je prazan.");

        var cleaned = new StringBuilder(64);
        foreach (var ch in formatted)
        {
            if (ch is '-' or ' ' or '\r' or '\n' or '\t')
                continue;
            cleaned.Append(ch);
        }

        if (cleaned.Length != KeySizeBytes * 2)
            throw new FormatException("Ključ za oporavak mora sadržavati 64 heksadecimalna znaka.");

        return Convert.FromHexString(cleaned.ToString());
    }

    /// <summary>
    /// Cryptographically secure password generator with configurable character classes.
    /// </summary>
    public static string GeneratePassword(
        int length = 20,
        bool includeUpper = true,
        bool includeLower = true,
        bool includeDigits = true,
        bool includeSymbols = true)
    {
        length = Math.Clamp(length, 8, 128);
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string digits = "23456789";
        const string symbols = "!@#$%^&*-_=+?";

        var pools = new List<string>();
        if (includeUpper) pools.Add(upper);
        if (includeLower) pools.Add(lower);
        if (includeDigits) pools.Add(digits);
        if (includeSymbols) pools.Add(symbols);

        if (pools.Count == 0)
            pools.Add(lower + digits);

        var all = string.Concat(pools);
        var chars = new char[length];

        // Guarantee at least one character from each selected pool
        var idx = 0;
        foreach (var pool in pools)
        {
            if (idx < length)
                chars[idx++] = pool[RandomNumberGenerator.GetInt32(pool.Length)];
        }

        for (; idx < length; idx++)
        {
            chars[idx] = all[RandomNumberGenerator.GetInt32(all.Length)];
        }

        // Fisher-Yates shuffle using CSPRNG
        for (var i = chars.Length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }

        return new string(chars);
    }

    private static void ValidateKey(byte[] key, string paramName)
    {
        if (key is null || key.Length != KeySizeBytes)
            throw new ArgumentException($"Ključ mora imati tačno {KeySizeBytes} bajtova.", paramName);
    }
}
