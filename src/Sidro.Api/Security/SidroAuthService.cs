using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Sidro.Api.Security;

public sealed class SidroAuthOptions
{
    public string? FixedLocalApiKey { get; set; }
    public bool RequireHostValidation { get; set; } = true;
}

public sealed class SidroAuthService
{
    public const string SessionCookieName = "sidro_session";

    private readonly byte[] _localKeyHash;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _oneTimeCodes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SessionInfo> _sessions = new(StringComparer.Ordinal);
    private byte[]? _extensionKeyHash;

    public string LocalApiKey { get; }

    public sealed record SessionInfo(string Actor, DateTimeOffset ExpiresAt);

    public SidroAuthService(SidroAuthOptions options, string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);

        if (!string.IsNullOrWhiteSpace(options.FixedLocalApiKey))
        {
            LocalApiKey = options.FixedLocalApiKey;
        }
        else
        {
            LocalApiKey = LoadOrCreateLocalKey(dataDirectory);
        }

        _localKeyHash = Sha256Bytes(LocalApiKey);
    }

    public void SetExtensionKeyHashHex(string? hashHex)
    {
        if (string.IsNullOrWhiteSpace(hashHex) || hashHex.Length != 64)
        {
            _extensionKeyHash = null;
            return;
        }
        _extensionKeyHash = Convert.FromHexString(hashHex);
    }

    public (string PlainKey, string HashHex) GenerateExtensionKey()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        var plain = "sidro_ext_" + Convert.ToHexStringLower(bytes);
        var hash = Sha256Bytes(plain);
        _extensionKeyHash = hash;
        return (plain, Convert.ToHexStringLower(hash));
    }

    public string IssueOneTimeCode(TimeSpan? lifetime = null)
    {
        CleanupExpired();
        var code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        _oneTimeCodes[code] = DateTimeOffset.UtcNow.Add(lifetime ?? TimeSpan.FromMinutes(2));
        return code;
    }

    public string? ExchangeOneTimeCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return null;

        CleanupExpired();
        if (!_oneTimeCodes.TryRemove(code.Trim(), out var expires) || expires < DateTimeOffset.UtcNow)
            return null;

        return CreateSession("web", TimeSpan.FromDays(7));
    }

    public string CreateSession(string actor, TimeSpan lifetime)
    {
        CleanupExpired();
        var sessionToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var sessionHash = Convert.ToHexStringLower(Sha256Bytes(sessionToken));
        _sessions[sessionHash] = new SessionInfo(actor, DateTimeOffset.UtcNow.Add(lifetime));
        return sessionToken;
    }

    public void RevokeSession(string? sessionToken)
    {
        if (string.IsNullOrWhiteSpace(sessionToken)) return;
        var hash = Convert.ToHexStringLower(Sha256Bytes(sessionToken));
        _sessions.TryRemove(hash, out _);
    }

    public string? AuthenticateBearer(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        var candidateHash = Sha256Bytes(token.Trim());
        if (CryptographicOperations.FixedTimeEquals(candidateHash, _localKeyHash))
            return "local";

        var extHash = _extensionKeyHash;
        if (extHash != null && CryptographicOperations.FixedTimeEquals(candidateHash, extHash))
            return "ext";

        return null;
    }

    public string? AuthenticateSessionCookie(string? cookieValue)
    {
        if (string.IsNullOrWhiteSpace(cookieValue))
            return null;

        var hash = Convert.ToHexStringLower(Sha256Bytes(cookieValue.Trim()));
        if (_sessions.TryGetValue(hash, out var info))
        {
            if (info.ExpiresAt > DateTimeOffset.UtcNow)
                return info.Actor;
            _sessions.TryRemove(hash, out _);
        }
        return null;
    }

    private void CleanupExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _oneTimeCodes)
        {
            if (kv.Value < now)
                _oneTimeCodes.TryRemove(kv.Key, out _);
        }
        foreach (var kv in _sessions)
        {
            if (kv.Value.ExpiresAt < now)
                _sessions.TryRemove(kv.Key, out _);
        }
    }

    private static byte[] Sha256Bytes(string value) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(value));

    private static string LoadOrCreateLocalKey(string dataDirectory)
    {
        var keyFile = Path.Combine(dataDirectory, "local.key");
        if (File.Exists(keyFile))
        {
            var existing = File.ReadAllText(keyFile).Trim();
            if (existing.Length >= 32)
                return existing;
        }

        var generated = "sidro_local_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(keyFile, generated);

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // Ignore if filesystem does not support chmod
            }
        }

        return generated;
    }
}
