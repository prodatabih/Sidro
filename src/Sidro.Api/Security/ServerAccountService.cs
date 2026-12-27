using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Sidro.Core;
using Sidro.Core.Entities;
using Sidro.Data;
using Sidro.Vault;

namespace Sidro.Api.Security;

public sealed record DeviceDto(
    string Id,
    string Name,
    string Platform,
    long LastPullSeq,
    string CreatedAt,
    string? LastSeenAt,
    string? RevokedAt,
    bool IsActive);

public sealed record PairedDeviceDto(
    DeviceDto Device,
    string DeviceToken);

public sealed record LoginResult(
    bool Success,
    bool RateLimited,
    string? SessionToken,
    string? ErrorCode,
    string? ErrorMessage);

/// <summary>
/// Server-mode account authentication (Argon2id password hash + optional RFC 6238 TOTP +
/// 5 attempts/minute rate limit with backoff) and device pairing/token management (Phase 7).
/// </summary>
public sealed class ServerAccountService
{
    public const int MaxLoginAttemptsPerMinute = 5;
    private static readonly ConcurrentDictionary<string, LoginBucket> LoginBuckets = new(StringComparer.Ordinal);

    private readonly SidroDbContext _db;
    private readonly SidroAuthService _auth;

    public ServerAccountService(SidroDbContext db, SidroAuthService auth)
    {
        _db = db;
        _auth = auth;
    }

    public static void ResetRateLimitsForTests() => LoginBuckets.Clear();

    public async Task<bool> IsAccountConfiguredAsync(CancellationToken ct = default)
    {
        return await _db.Settings.AsNoTracking()
            .AnyAsync(s => s.Key == "server_password_hash" && s.Value != "", ct);
    }

    public async Task ConfigureAccountPasswordAsync(string password, string? totpSecretBase32 = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 8)
            throw new ArgumentException("Lozinka naloga mora imati najmanje 8 znakova.", nameof(password));

        var salt = VaultCrypto.GenerateRandomBytes(VaultCrypto.SaltSizeBytes);
        var hash = VaultCrypto.DeriveKek(password, salt, new VaultKdfParams(65536, 3, 1));
        var encoded = $"argon2id$65536$3$1${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
        CryptographicOperations.ZeroMemory(hash);

        await UpsertSettingAsync("server_password_hash", encoded, ct);
        if (!string.IsNullOrWhiteSpace(totpSecretBase32))
        {
            await UpsertSettingAsync("server_totp_secret", totpSecretBase32.Trim().ToUpperInvariant(), ct);
        }
    }

    public async Task<LoginResult> LoginAsync(string clientKey, string? password, string? totpCode, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var bucket = LoginBuckets.GetOrAdd(clientKey, _ => new LoginBucket());
        lock (bucket)
        {
            var cutoff = now.AddMinutes(-1);
            while (bucket.Failures.Count > 0 && bucket.Failures.Peek() < cutoff)
                bucket.Failures.Dequeue();

            if (bucket.BlockedUntil > now || bucket.Failures.Count >= MaxLoginAttemptsPerMinute)
            {
                return new LoginResult(false, true, null, "rate_limited",
                    "Previše pokušaja prijave. Pokušaj ponovo za minut.");
            }
        }

        if (string.IsNullOrEmpty(password))
        {
            RecordFailure(bucket, now);
            return new LoginResult(false, false, null, "unauthorized", "Lozinka je obavezna.");
        }

        var storedHash = await _db.Settings.AsNoTracking()
            .Where(s => s.Key == "server_password_hash")
            .Select(s => s.Value)
            .FirstOrDefaultAsync(ct);

        if (string.IsNullOrWhiteSpace(storedHash) || !VerifyPasswordHash(password, storedHash))
        {
            RecordFailure(bucket, now);
            return new LoginResult(false, false, null, "unauthorized", "Pogrešna lozinka naloga.");
        }

        var totpSecret = await _db.Settings.AsNoTracking()
            .Where(s => s.Key == "server_totp_secret")
            .Select(s => s.Value)
            .FirstOrDefaultAsync(ct);

        if (!string.IsNullOrWhiteSpace(totpSecret) && !VerifyTotp(totpSecret, totpCode))
        {
            RecordFailure(bucket, now);
            return new LoginResult(false, false, null, "invalid_totp", "Neispravan TOTP kod.");
        }

        lock (bucket)
        {
            bucket.Failures.Clear();
            bucket.BlockedUntil = DateTimeOffset.MinValue;
        }

        var sessionToken = _auth.CreateSession("account", TimeSpan.FromDays(14));
        return new LoginResult(true, false, sessionToken, null, null);
    }

    public async Task<PairedDeviceDto> PairDeviceAsync(string name, string platform, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Naziv uređaja je obavezan.", nameof(name));

        var rawToken = "sidro_dev_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var hash = Sha256Hex(rawToken);
        var now = SidroTime.UtcNow();

        var entity = new DeviceEntity
        {
            Id = SidroIds.NewManualId(),
            Name = name.Trim(),
            Platform = string.IsNullOrWhiteSpace(platform) ? "desktop" : platform.Trim().ToLowerInvariant(),
            TokenHash = hash,
            LastPullSeq = 0,
            CreatedAt = now,
            LastSeenAt = null,
            RevokedAt = null
        };

        _db.Devices.Add(entity);
        await _db.SaveChangesAsync(ct);
        return new PairedDeviceDto(ToDto(entity), rawToken);
    }

    public async Task<IReadOnlyList<DeviceDto>> ListDevicesAsync(CancellationToken ct = default)
    {
        var list = await _db.Devices.AsNoTracking()
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync(ct);
        return list.Select(ToDto).ToList();
    }

    public async Task<bool> RevokeDeviceAsync(string id, CancellationToken ct = default)
    {
        var entity = await _db.Devices.FirstOrDefaultAsync(d => d.Id == id, ct);
        if (entity == null) return false;

        if (entity.RevokedAt == null)
        {
            entity.RevokedAt = SidroTime.UtcNow();
            await _db.SaveChangesAsync(ct);
        }
        return true;
    }

    public async Task<DeviceEntity?> AuthenticateDeviceTokenAsync(string rawToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken) || !rawToken.StartsWith("sidro_dev_", StringComparison.Ordinal))
            return null;

        var candidate = Encoding.UTF8.GetBytes(Sha256Hex(rawToken.Trim()));
        var activeDevices = await _db.Devices.Where(d => d.RevokedAt == null).ToListAsync(ct);

        foreach (var dev in activeDevices)
        {
            var stored = Encoding.UTF8.GetBytes(dev.TokenHash);
            if (stored.Length == candidate.Length && CryptographicOperations.FixedTimeEquals(stored, candidate))
            {
                dev.LastSeenAt = SidroTime.UtcNow();
                await _db.SaveChangesAsync(ct);
                return dev;
            }
        }

        return null;
    }

    public static bool VerifyPasswordHash(string password, string encoded)
    {
        var parts = encoded.Split('$');
        if (parts.Length != 6 || parts[0] != "argon2id")
            return false;

        if (!int.TryParse(parts[1], out var m) ||
            !int.TryParse(parts[2], out var t) ||
            !int.TryParse(parts[3], out var p))
            return false;

        byte[] salt, expected;
        try
        {
            salt = Convert.FromBase64String(parts[4]);
            expected = Convert.FromBase64String(parts[5]);
        }
        catch
        {
            return false;
        }

        var kdfParams = new VaultKdfParams(m, t, p);
        var actual = VaultCrypto.DeriveKek(password, salt, kdfParams);
        try
        {
            if (actual.Length == expected.Length && CryptographicOperations.FixedTimeEquals(actual, expected))
                return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(actual);
        }

        // Backwards compatibility for server_password_hash generated before UTF-8 KDF normalization
        var legacy = VaultCrypto.DeriveKekLegacyUtf16Le(password, salt, kdfParams);
        try
        {
            return legacy.Length == expected.Length && CryptographicOperations.FixedTimeEquals(legacy, expected);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(legacy);
        }
    }

    /// <summary>
    /// Standard RFC 6238 TOTP (6 digits, 30s window, ±1 step tolerance).
    /// </summary>
    public static bool VerifyTotp(string base32Secret, string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        var cleanCode = code.Trim().Replace(" ", "", StringComparison.Ordinal);
        if (cleanCode.Length != 6) return false;

        var key = Base32Decode(base32Secret);
        if (key.Length == 0) return false;

        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
        for (long delta = -1; delta <= 1; delta++)
        {
            var expected = ComputeTotpCode(key, step + delta);
            if (CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(cleanCode),
                    Encoding.ASCII.GetBytes(expected)))
            {
                return true;
            }
        }
        return false;
    }

    public static string ComputeTotpCode(byte[] key, long counter)
    {
        Span<byte> msg = stackalloc byte[8];
        for (var i = 7; i >= 0; i--)
        {
            msg[i] = (byte)(counter & 0xff);
            counter >>= 8;
        }

        using var hmac = new HMACSHA1(key);
        var hash = hmac.ComputeHash(msg.ToArray());
        var offset = hash[^1] & 0x0f;
        var binary = ((hash[offset] & 0x7f) << 24) |
                     ((hash[offset + 1] & 0xff) << 16) |
                     ((hash[offset + 2] & 0xff) << 8) |
                     (hash[offset + 3] & 0xff);
        return (binary % 1_000_000).ToString("D6");
    }

    private static byte[] Base32Decode(string input)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var cleaned = input.Trim().Replace("=", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();
        var bits = 0;
        var value = 0;
        var output = new List<byte>();
        foreach (var c in cleaned)
        {
            var idx = alphabet.IndexOf(c);
            if (idx < 0) return [];
            value = (value << 5) | idx;
            bits += 5;
            if (bits >= 8)
            {
                output.Add((byte)((value >> (bits - 8)) & 0xff));
                bits -= 8;
            }
        }
        return output.ToArray();
    }

    private async Task UpsertSettingAsync(string key, string value, CancellationToken ct)
    {
        var now = SidroTime.UtcNow();
        var existing = await _db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (existing == null)
            _db.Settings.Add(new SettingEntity { Key = key, Value = value, UpdatedAt = now });
        else
        {
            existing.Value = value;
            existing.UpdatedAt = now;
        }
        await _db.SaveChangesAsync(ct);
    }

    private static void RecordFailure(LoginBucket bucket, DateTimeOffset now)
    {
        lock (bucket)
        {
            bucket.Failures.Enqueue(now);
            if (bucket.Failures.Count >= MaxLoginAttemptsPerMinute)
                bucket.BlockedUntil = now.AddMinutes(1);
        }
    }

    private static string Sha256Hex(string input) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    private static DeviceDto ToDto(DeviceEntity d) =>
        new(d.Id, d.Name, d.Platform, d.LastPullSeq, d.CreatedAt, d.LastSeenAt, d.RevokedAt, d.RevokedAt == null);

    private sealed class LoginBucket
    {
        public Queue<DateTimeOffset> Failures { get; } = new();
        public DateTimeOffset BlockedUntil { get; set; } = DateTimeOffset.MinValue;
    }
}
