using System.Text.Json.Serialization;

namespace Sidro.Vault;

public sealed class VaultOptions
{
    public string VaultDbPath { get; set; } = string.Empty;
    public string DeviceId { get; set; } = "local";
}

public sealed record VaultKdfParams(
    [property: JsonPropertyName("m")] int M = 65536,
    [property: JsonPropertyName("t")] int T = 3,
    [property: JsonPropertyName("p")] int P = 1);

public sealed class VaultMetaRecord
{
    public string Id { get; set; } = "vault";
    public string Kdf { get; set; } = "argon2id";
    public string KdfParamsJson { get; set; } = """{"m":65536,"t":3,"p":1}""";
    public string Salt { get; set; } = string.Empty;
    public string WrappedVkPassword { get; set; } = string.Empty;
    public string WrappedVkRecovery { get; set; } = string.Empty;
    public int KeyVersion { get; set; } = 1;
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
    public string UpdatedBy { get; set; } = string.Empty;
    public bool IsDeleted { get; set; }
    public long? ServerSeq { get; set; }
    public bool Dirty { get; set; } = true;
}

public sealed class VaultItemCipherRecord
{
    public string Id { get; set; } = string.Empty;
    public string PayloadEncrypted { get; set; } = string.Empty;
    public string Nonce { get; set; } = string.Empty;
    public int KeyVersion { get; set; } = 1;
    public string CreatedAt { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
    public string UpdatedBy { get; set; } = string.Empty;
    public bool IsDeleted { get; set; }
    public long? ServerSeq { get; set; }
    public bool Dirty { get; set; } = true;
}

public sealed record VaultPayload(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("kind")] string Kind,       // password | card | pin | note
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("secret")] string Secret,
    [property: JsonPropertyName("pin")] string Pin,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("notes")] string Notes);

public sealed record VaultEntry(
    string Id,
    VaultPayload Payload,
    int KeyVersion,
    string CreatedAt,
    string UpdatedAt);

public sealed record VaultExportPackage(
    [property: JsonPropertyName("formatVersion")] int FormatVersion,
    [property: JsonPropertyName("exportedAt")] string ExportedAt,
    [property: JsonPropertyName("meta")] VaultMetaRecord Meta,
    [property: JsonPropertyName("items")] IReadOnlyList<VaultItemCipherRecord> Items);

public static class VaultKinds
{
    public const string Password = "password";
    public const string Card = "card";
    public const string Pin = "pin";
    public const string Note = "note";
}
