using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Sidro.Core;
using Sidro.Core.Entities;
using Sidro.Data;

namespace Sidro.Mcp;

/// <summary>
/// Manages MCP client tokens (`sidro_mcp_<64hex>`), SHA-256 hash storage, 90-day expiry,
/// per-token scope management, revocation, and 60 calls/minute sliding-window rate limiting.
/// </summary>
public sealed class AiConnectionService
{
    public const int MaxCallsPerMinute = 60;
    public const int TokenTtlDays = 90;

    // Shared in-memory sliding window per connection ID
    private static readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> RateWindows = new(StringComparer.Ordinal);

    private readonly SidroDbContext _db;

    public AiConnectionService(SidroDbContext db)
    {
        _db = db;
    }

    public async Task<CreatedAiConnectionDto> CreateAsync(string name, bool allowWrite = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Naziv AI konekcije je obavezan.", nameof(name));

        var rawBytes = RandomNumberGenerator.GetBytes(32);
        var plainToken = "sidro_mcp_" + Convert.ToHexString(rawBytes).ToLowerInvariant();
        var hash = Sha256Hex(plainToken);

        var now = DateTimeOffset.UtcNow;
        var scopes = allowWrite
            ? $"{McpScopes.Read},{McpScopes.Capture},{McpScopes.Propose},{McpScopes.Write}"
            : $"{McpScopes.Read},{McpScopes.Capture},{McpScopes.Propose}";

        var entity = new AiConnectionEntity
        {
            Id = SidroIds.NewManualId(),
            Name = name.Trim(),
            TokenHash = hash,
            Scopes = scopes,
            CreatedAt = now.ToString("O"),
            ExpiresAt = now.AddDays(TokenTtlDays).ToString("O"),
            LastUsedAt = null,
            RevokedAt = null
        };

        _db.AiConnections.Add(entity);
        await _db.SaveChangesAsync(ct);

        return new CreatedAiConnectionDto(ToDto(entity), plainToken);
    }

    public async Task<IReadOnlyList<AiConnectionDto>> ListAsync(CancellationToken ct = default)
    {
        var entities = await _db.AiConnections.AsNoTracking()
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync(ct);

        return entities.Select(ToDto).ToList();
    }

    public async Task<AiConnectionDto?> UpdateWriteScopeAsync(string id, bool allowWrite, CancellationToken ct = default)
    {
        var entity = await _db.AiConnections.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (entity == null || entity.RevokedAt != null)
            return null;

        var set = ParseScopes(entity.Scopes);
        set.Add(McpScopes.Read);
        set.Add(McpScopes.Capture);
        set.Add(McpScopes.Propose);
        if (allowWrite) set.Add(McpScopes.Write);
        else set.Remove(McpScopes.Write);

        entity.Scopes = string.Join(',', set.OrderBy(x => x, StringComparer.Ordinal));
        await _db.SaveChangesAsync(ct);
        return ToDto(entity);
    }

    public async Task<bool> RevokeAsync(string id, CancellationToken ct = default)
    {
        var entity = await _db.AiConnections.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (entity == null)
            return false;

        if (entity.RevokedAt == null)
        {
            entity.RevokedAt = SidroTime.UtcNow();
            await _db.SaveChangesAsync(ct);
        }

        RateWindows.TryRemove(id, out _);
        return true;
    }

    public async Task<McpAuthResult> AuthenticateAsync(string rawToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken) || !rawToken.StartsWith("sidro_mcp_", StringComparison.Ordinal))
        {
            return new McpAuthResult(null, false, "unauthorized", "Nevažeći MCP token.");
        }

        var candidateHashBytes = Encoding.UTF8.GetBytes(Sha256Hex(rawToken.Trim()));
        var candidates = await _db.AiConnections
            .Where(c => c.RevokedAt == null)
            .ToListAsync(ct);

        AiConnectionEntity? matched = null;
        foreach (var conn in candidates)
        {
            var storedHashBytes = Encoding.UTF8.GetBytes(conn.TokenHash);
            if (storedHashBytes.Length == candidateHashBytes.Length &&
                CryptographicOperations.FixedTimeEquals(storedHashBytes, candidateHashBytes))
            {
                matched = conn;
                break;
            }
        }

        if (matched == null)
        {
            return new McpAuthResult(null, false, "unauthorized", "MCP token nije prepoznat ili je opozvan.");
        }

        var now = DateTimeOffset.UtcNow;
        if (DateTimeOffset.TryParse(matched.ExpiresAt, out var expiresAt) && expiresAt <= now)
        {
            return new McpAuthResult(null, false, "token_expired", "MCP token je istekao.");
        }

        // Enforce 60 calls/minute sliding window per token
        if (!TryConsumeRateLimit(matched.Id, now))
        {
            return new McpAuthResult(null, true, "rate_limited", $"Prekoračeno ograničenje od {MaxCallsPerMinute} poziva u minuti.");
        }

        matched.LastUsedAt = now.ToString("O");
        await _db.SaveChangesAsync(ct);

        var ctx = new AiConnectionContext(matched.Id, matched.Name, ParseScopes(matched.Scopes));
        return new McpAuthResult(ctx, false);
    }

    public static void ResetRateLimitsForTests() => RateWindows.Clear();

    private static bool TryConsumeRateLimit(string connectionId, DateTimeOffset now)
    {
        var window = RateWindows.GetOrAdd(connectionId, _ => new Queue<DateTimeOffset>());
        lock (window)
        {
            var cutoff = now.AddMinutes(-1);
            while (window.Count > 0 && window.Peek() < cutoff)
            {
                window.Dequeue();
            }

            if (window.Count >= MaxCallsPerMinute)
                return false;

            window.Enqueue(now);
            return true;
        }
    }

    private static string Sha256Hex(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static HashSet<string> ParseScopes(string scopesCsv) =>
        scopesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);

    private static AiConnectionDto ToDto(AiConnectionEntity e)
    {
        var scopes = ParseScopes(e.Scopes).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var expired = DateTimeOffset.TryParse(e.ExpiresAt, out var exp) && exp <= DateTimeOffset.UtcNow;
        var active = e.RevokedAt == null && !expired;
        return new AiConnectionDto(
            e.Id, e.Name, scopes, scopes.Contains(McpScopes.Write),
            e.CreatedAt, e.ExpiresAt, e.LastUsedAt, e.RevokedAt, active);
    }
}
