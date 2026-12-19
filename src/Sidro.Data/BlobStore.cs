using Sidro.Core;

namespace Sidro.Data;

public sealed class BlobStore
{
    private readonly string _blobsDirectory;

    public BlobStore(SidroDataOptions options)
    {
        _blobsDirectory = options.BlobsDirectory;
        Directory.CreateDirectory(_blobsDirectory);
    }

    public string GetBlobPath(string sha256Hex)
    {
        var normalized = sha256Hex.Trim().ToLowerInvariant();
        if (normalized.Length != 64 || !normalized.All(Uri.IsHexDigit))
            throw new ArgumentException("Neispravan SHA-256 heš.", nameof(sha256Hex));

        var prefix = normalized[..2];
        return Path.Combine(_blobsDirectory, prefix, normalized);
    }

    public bool Exists(string sha256Hex) => File.Exists(GetBlobPath(sha256Hex));

    public async Task<(string Sha256, long SizeBytes)> SaveAsync(byte[] data, CancellationToken ct = default)
    {
        var sha256 = SidroIds.ComputeSha256Hex(data);
        var targetPath = GetBlobPath(sha256);

        if (File.Exists(targetPath))
        {
            return (sha256, data.LongLength);
        }

        var dir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(dir);

        var tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(tempPath, data, ct);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignore cleanup failure */ }
            }
        }

        return (sha256, data.LongLength);
    }

    public async Task<byte[]?> ReadAsync(string sha256Hex, CancellationToken ct = default)
    {
        var path = GetBlobPath(sha256Hex);
        if (!File.Exists(path))
            return null;

        return await File.ReadAllBytesAsync(path, ct);
    }

    public Stream? OpenRead(string sha256Hex)
    {
        var path = GetBlobPath(sha256Hex);
        if (!File.Exists(path))
            return null;

        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }
}
