using System.Security.Cryptography;
using System.Text;

namespace Sidro.Core;

public static class SidroIds
{
    // Fixed Sidro v3 UUIDv5 namespace — never change once released.
    public static readonly Guid NamespaceSidro = Guid.Parse("d8a9c4b0-7f31-4e6a-9c12-5a7b8e9f0c1d");

    // Fixed deterministic IDs for default statuses (prevents duplicates across devices during sync).
    public static readonly string StatusInbox = UuidV5(NamespaceSidro, "seed:status:inbox");
    public static readonly string StatusInProgress = UuidV5(NamespaceSidro, "seed:status:in_progress");
    public static readonly string StatusWaiting = UuidV5(NamespaceSidro, "seed:status:waiting");
    public static readonly string StatusDone = UuidV5(NamespaceSidro, "seed:status:done");

    // Fixed deterministic IDs for default categories.
    public static readonly string CategoryWork = UuidV5(NamespaceSidro, "seed:category:posao");
    public static readonly string CategoryBills = UuidV5(NamespaceSidro, "seed:category:racuni");
    public static readonly string CategoryPersonal = UuidV5(NamespaceSidro, "seed:category:licno");
    public static readonly string CategoryFinance = UuidV5(NamespaceSidro, "seed:category:finansije");
    public static readonly string CategoryProjects = UuidV5(NamespaceSidro, "seed:category:projekti");

    public static string NewManualId() => Guid.CreateVersion7().ToString("D");

    public static string NormalizeMessageId(string rawMessageId)
    {
        var trimmed = rawMessageId.Trim();
        if (trimmed.StartsWith('<') && trimmed.EndsWith('>') && trimmed.Length >= 2)
        {
            trimmed = trimmed[1..^1].Trim();
        }
        return trimmed.ToLowerInvariant();
    }

    public static (string ItemId, string SourceRef) ForEmail(
        string? messageId,
        string? senderEmail,
        string? subject,
        string? dateHeader,
        string? body)
    {
        string sourceRef;
        if (!string.IsNullOrWhiteSpace(messageId))
        {
            var normalized = NormalizeMessageId(messageId);
            sourceRef = $"msg:{normalized}";
        }
        else
        {
            var fallbackInput = $"{(senderEmail ?? "").Trim().ToLowerInvariant()}|{(subject ?? "").Trim()}|{(dateHeader ?? "").Trim()}|{(body ?? "").Trim()}";
            sourceRef = $"msg:sha256:{ComputeSha256Hex(Encoding.UTF8.GetBytes(fallbackInput))}";
        }

        return (UuidV5(NamespaceSidro, sourceRef), sourceRef);
    }

    public static (string ItemId, string SourceRef) ForStandalonePdf(string sha256Hex)
    {
        var normalized = sha256Hex.Trim().ToLowerInvariant();
        var sourceRef = $"pdf:{normalized}";
        return (UuidV5(NamespaceSidro, sourceRef), sourceRef);
    }

    public static string ForAttachment(string itemId, string sha256Hex) =>
        UuidV5(NamespaceSidro, $"{itemId.Trim().ToLowerInvariant()}:{sha256Hex.Trim().ToLowerInvariant()}");

    public static string ComputeSha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexStringLower(hash);
    }

    public static string ComputeSha256Hex(Stream stream)
    {
        var hash = SHA256.HashData(stream);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// RFC 4122 UUID version 5 (SHA-1 name-based).
    /// </summary>
    public static string UuidV5(Guid namespaceId, string name)
    {
        var nsBytes = namespaceId.ToByteArray();
        SwapByteOrder(nsBytes);

        var nameBytes = Encoding.UTF8.GetBytes(name);
        var buffer = new byte[nsBytes.Length + nameBytes.Length];
        Buffer.BlockCopy(nsBytes, 0, buffer, 0, nsBytes.Length);
        Buffer.BlockCopy(nameBytes, 0, buffer, nsBytes.Length, nameBytes.Length);

        var hash = SHA1.HashData(buffer);
        var result = new byte[16];
        Array.Copy(hash, 0, result, 0, 16);

        // Set version to 5 (0101)
        result[6] = (byte)((result[6] & 0x0F) | (5 << 4));
        // Set variant to RFC 4122 (10xx)
        result[8] = (byte)((result[8] & 0x3F) | 0x80);

        SwapByteOrder(result);
        return new Guid(result).ToString("D");
    }

    private static void SwapByteOrder(byte[] guid)
    {
        (guid[0], guid[3]) = (guid[3], guid[0]);
        (guid[1], guid[2]) = (guid[2], guid[1]);
        (guid[4], guid[5]) = (guid[5], guid[4]);
        (guid[6], guid[7]) = (guid[7], guid[6]);
    }
}
