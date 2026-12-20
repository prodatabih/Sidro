using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sidro.Core;

namespace Sidro.Vault;

/// <summary>
/// In-memory unlocked session for Sidro Sef.
/// Holds the unwrapped 32-byte Vault Key (VK) and decrypted entries ONLY while unlocked.
/// Zeroes key bytes immediately on Lock() or Dispose().
/// </summary>
public sealed class VaultSession : IDisposable
{
    private readonly VaultStore _store;
    private readonly string _deviceId;
    private readonly object _gate = new();

    private byte[]? _vaultKey;
    private int _keyVersion = 1;
    private List<VaultEntry> _entries = [];

    private static readonly JsonSerializerOptions ExportJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public VaultSession(VaultStore store, string deviceId = "local")
    {
        _store = store;
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? "local" : deviceId;
    }

    public bool IsUnlocked
    {
        get { lock (_gate) return _vaultKey != null; }
    }

    public int KeyVersion
    {
        get { lock (_gate) return _keyVersion; }
    }

    public IReadOnlyList<VaultEntry> Entries
    {
        get { lock (_gate) return _entries.ToList(); }
    }

    public async Task<bool> IsInitializedAsync(CancellationToken ct = default) =>
        await _store.GetMetaAsync(ct) != null;

    /// <summary>
    /// Creates a brand new Sef: generates salt, VK, and RK; wraps VK with both KEK and RK;
    /// persists vault_meta; unlocks the session; returns the formatted Recovery Key (display once!).
    /// </summary>
    public async Task<string> CreateVaultAsync(
        string masterPassword,
        VaultKdfParams? kdfParams = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(masterPassword) || masterPassword.Length < 8)
            throw new ArgumentException("Master lozinka mora imati najmanje 8 znakova.", nameof(masterPassword));

        var existing = await _store.GetMetaAsync(ct);
        if (existing != null)
            throw new InvalidOperationException("Sef je već kreiran.");

        var effectiveParams = kdfParams ?? new VaultKdfParams();
        var salt = VaultCrypto.GenerateRandomBytes(VaultCrypto.SaltSizeBytes);
        var vk = VaultCrypto.GenerateRandomBytes(VaultCrypto.KeySizeBytes);
        var rk = VaultCrypto.GenerateRandomBytes(VaultCrypto.KeySizeBytes);
        byte[]? kek = null;

        try
        {
            kek = VaultCrypto.DeriveKek(masterPassword, salt, effectiveParams);
            var wrappedByPassword = VaultCrypto.WrapKey(kek, vk, VaultCrypto.WrapVkPasswordAad);
            var wrappedByRecovery = VaultCrypto.WrapKey(rk, vk, VaultCrypto.WrapVkRecoveryAad);
            var recoveryFormatted = VaultCrypto.FormatRecoveryKey(rk);

            var now = SidroTime.UtcNow();
            var meta = new VaultMetaRecord
            {
                Id = "vault",
                Kdf = "argon2id",
                KdfParamsJson = VaultCrypto.SerializeKdfParams(effectiveParams),
                Salt = Convert.ToBase64String(salt),
                WrappedVkPassword = wrappedByPassword,
                WrappedVkRecovery = wrappedByRecovery,
                KeyVersion = 1,
                CreatedAt = now,
                UpdatedAt = now,
                UpdatedBy = _deviceId,
                IsDeleted = false,
                Dirty = true
            };

            await _store.SaveMetaAsync(meta, rejectDifferentExisting: false, ct);

            lock (_gate)
            {
                ZeroKeyLocked();
                _vaultKey = vk;
                _keyVersion = 1;
                _entries = [];
            }

            vk = null!; // ownership transferred to _vaultKey
            return recoveryFormatted;
        }
        finally
        {
            if (kek != null) CryptographicOperations.ZeroMemory(kek);
            CryptographicOperations.ZeroMemory(rk);
            if (vk != null) CryptographicOperations.ZeroMemory(vk);
        }
    }

    /// <summary>
    /// Unlocks the Sef with the master password (single Argon2id derivation regardless of item count),
    /// unwraps VK, and decrypts all active entries into memory.
    /// Throws CryptographicException if the password is wrong.
    /// </summary>
    public async Task UnlockAsync(string masterPassword, CancellationToken ct = default)
    {
        var meta = await _store.GetMetaAsync(ct)
                   ?? throw new InvalidOperationException("Sef još nije kreiran.");

        var salt = Convert.FromBase64String(meta.Salt);
        var kdfParams = VaultCrypto.ParseKdfParams(meta.KdfParamsJson);
        byte[]? kek = null;
        byte[]? vk = null;

        try
        {
            kek = VaultCrypto.DeriveKek(masterPassword, salt, kdfParams);
            vk = VaultCrypto.UnwrapKey(kek, meta.WrappedVkPassword, VaultCrypto.WrapVkPasswordAad);

            var cipherItems = await _store.GetItemsAsync(includeDeleted: false, ct);
            var decrypted = new List<VaultEntry>(cipherItems.Count);
            foreach (var rec in cipherItems)
            {
                var payload = VaultCrypto.DecryptItem(vk, rec.Id, rec.KeyVersion, rec.PayloadEncrypted, rec.Nonce);
                decrypted.Add(new VaultEntry(rec.Id, payload, rec.KeyVersion, rec.CreatedAt, rec.UpdatedAt));
            }

            decrypted.Sort((a, b) => string.Compare(a.Payload.Title, b.Payload.Title, StringComparison.CurrentCultureIgnoreCase));

            lock (_gate)
            {
                ZeroKeyLocked();
                _vaultKey = vk;
                _keyVersion = meta.KeyVersion;
                _entries = decrypted;
            }

            vk = null!;
        }
        finally
        {
            if (kek != null) CryptographicOperations.ZeroMemory(kek);
            if (vk != null) CryptographicOperations.ZeroMemory(vk);
        }
    }

    /// <summary>
    /// Locks Sef immediately: zeroes VK in memory and discards all decrypted entries.
    /// </summary>
    public void Lock()
    {
        lock (_gate)
        {
            ZeroKeyLocked();
            _entries.Clear();
        }
    }

    /// <summary>
    /// Changes master password by generating a new salt and KEK and re-wrapping ONLY VK in vault_meta.
    /// Touches ZERO rows in vault_items (AC-10).
    /// </summary>
    public async Task ChangeMasterPasswordAsync(string currentPassword, string newPassword, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 8)
            throw new ArgumentException("Nova master lozinka mora imati najmanje 8 znakova.", nameof(newPassword));

        var meta = await _store.GetMetaAsync(ct)
                   ?? throw new InvalidOperationException("Sef još nije kreiran.");

        var oldSalt = Convert.FromBase64String(meta.Salt);
        var kdfParams = VaultCrypto.ParseKdfParams(meta.KdfParamsJson);
        byte[]? oldKek = null;
        byte[]? vk = null;
        byte[]? newKek = null;

        try
        {
            oldKek = VaultCrypto.DeriveKek(currentPassword, oldSalt, kdfParams);
            vk = VaultCrypto.UnwrapKey(oldKek, meta.WrappedVkPassword, VaultCrypto.WrapVkPasswordAad);

            var newSalt = VaultCrypto.GenerateRandomBytes(VaultCrypto.SaltSizeBytes);
            newKek = VaultCrypto.DeriveKek(newPassword, newSalt, kdfParams);
            var newWrapped = VaultCrypto.WrapKey(newKek, vk, VaultCrypto.WrapVkPasswordAad);

            meta.Salt = Convert.ToBase64String(newSalt);
            meta.WrappedVkPassword = newWrapped;
            meta.UpdatedAt = SidroTime.UtcNow();
            meta.UpdatedBy = _deviceId;
            meta.Dirty = true;

            await _store.SaveMetaAsync(meta, rejectDifferentExisting: false, ct);
        }
        finally
        {
            if (oldKek != null) CryptographicOperations.ZeroMemory(oldKek);
            if (vk != null) CryptographicOperations.ZeroMemory(vk);
            if (newKek != null) CryptographicOperations.ZeroMemory(newKek);
        }
    }

    /// <summary>
    /// Recovers the Sef using the printed Recovery Key (RK) and sets a new master password (AC-10).
    /// Does not modify any rows in vault_items.
    /// </summary>
    public async Task RecoverWithRecoveryKeyAsync(string recoveryKeyFormatted, string newMasterPassword, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newMasterPassword) || newMasterPassword.Length < 8)
            throw new ArgumentException("Nova master lozinka mora imati najmanje 8 znakova.", nameof(newMasterPassword));

        var meta = await _store.GetMetaAsync(ct)
                   ?? throw new InvalidOperationException("Sef još nije kreiran.");

        var rk = VaultCrypto.ParseRecoveryKey(recoveryKeyFormatted);
        byte[]? vk = null;
        byte[]? newKek = null;

        try
        {
            vk = VaultCrypto.UnwrapKey(rk, meta.WrappedVkRecovery, VaultCrypto.WrapVkRecoveryAad);

            var kdfParams = VaultCrypto.ParseKdfParams(meta.KdfParamsJson);
            var newSalt = VaultCrypto.GenerateRandomBytes(VaultCrypto.SaltSizeBytes);
            newKek = VaultCrypto.DeriveKek(newMasterPassword, newSalt, kdfParams);

            meta.Salt = Convert.ToBase64String(newSalt);
            meta.WrappedVkPassword = VaultCrypto.WrapKey(newKek, vk, VaultCrypto.WrapVkPasswordAad);
            meta.UpdatedAt = SidroTime.UtcNow();
            meta.UpdatedBy = _deviceId;
            meta.Dirty = true;

            await _store.SaveMetaAsync(meta, rejectDifferentExisting: false, ct);

            // Also unlock the session so user can immediately access entries
            var cipherItems = await _store.GetItemsAsync(includeDeleted: false, ct);
            var decrypted = new List<VaultEntry>(cipherItems.Count);
            foreach (var rec in cipherItems)
            {
                var payload = VaultCrypto.DecryptItem(vk, rec.Id, rec.KeyVersion, rec.PayloadEncrypted, rec.Nonce);
                decrypted.Add(new VaultEntry(rec.Id, payload, rec.KeyVersion, rec.CreatedAt, rec.UpdatedAt));
            }
            decrypted.Sort((a, b) => string.Compare(a.Payload.Title, b.Payload.Title, StringComparison.CurrentCultureIgnoreCase));

            lock (_gate)
            {
                ZeroKeyLocked();
                _vaultKey = vk;
                _keyVersion = meta.KeyVersion;
                _entries = decrypted;
            }
            vk = null!;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rk);
            if (newKek != null) CryptographicOperations.ZeroMemory(newKek);
            if (vk != null) CryptographicOperations.ZeroMemory(vk);
        }
    }

    /// <summary>
    /// Manual key rotation: generates new VK & RK, increments key_version, re-encrypts ALL items atomically.
    /// Returns the new Recovery Key (must be saved by user).
    /// </summary>
    public async Task<string> RotateVaultKeyAsync(string masterPassword, CancellationToken ct = default)
    {
        var meta = await _store.GetMetaAsync(ct)
                   ?? throw new InvalidOperationException("Sef još nije kreiran.");

        var oldSalt = Convert.FromBase64String(meta.Salt);
        var kdfParams = VaultCrypto.ParseKdfParams(meta.KdfParamsJson);
        byte[]? oldKek = null;
        byte[]? oldVk = null;
        byte[]? newVk = null;
        byte[]? newRk = null;
        byte[]? newKek = null;

        try
        {
            oldKek = VaultCrypto.DeriveKek(masterPassword, oldSalt, kdfParams);
            oldVk = VaultCrypto.UnwrapKey(oldKek, meta.WrappedVkPassword, VaultCrypto.WrapVkPasswordAad);

            var existingCipherItems = await _store.GetItemsAsync(includeDeleted: false, ct);
            var newVersion = meta.KeyVersion + 1;
            var now = SidroTime.UtcNow();

            newVk = VaultCrypto.GenerateRandomBytes(VaultCrypto.KeySizeBytes);
            newRk = VaultCrypto.GenerateRandomBytes(VaultCrypto.KeySizeBytes);
            var newSalt = VaultCrypto.GenerateRandomBytes(VaultCrypto.SaltSizeBytes);
            newKek = VaultCrypto.DeriveKek(masterPassword, newSalt, kdfParams);

            var reencryptedRecords = new List<VaultItemCipherRecord>(existingCipherItems.Count);
            var decryptedEntries = new List<VaultEntry>(existingCipherItems.Count);

            foreach (var rec in existingCipherItems)
            {
                var payload = VaultCrypto.DecryptItem(oldVk, rec.Id, rec.KeyVersion, rec.PayloadEncrypted, rec.Nonce);
                var (cipherB64, nonceB64) = VaultCrypto.EncryptItem(newVk, rec.Id, newVersion, payload);

                reencryptedRecords.Add(new VaultItemCipherRecord
                {
                    Id = rec.Id,
                    PayloadEncrypted = cipherB64,
                    Nonce = nonceB64,
                    KeyVersion = newVersion,
                    CreatedAt = rec.CreatedAt,
                    UpdatedAt = now,
                    UpdatedBy = _deviceId,
                    IsDeleted = false,
                    Dirty = true
                });

                decryptedEntries.Add(new VaultEntry(rec.Id, payload, newVersion, rec.CreatedAt, now));
            }

            meta.Salt = Convert.ToBase64String(newSalt);
            meta.WrappedVkPassword = VaultCrypto.WrapKey(newKek, newVk, VaultCrypto.WrapVkPasswordAad);
            meta.WrappedVkRecovery = VaultCrypto.WrapKey(newRk, newVk, VaultCrypto.WrapVkRecoveryAad);
            meta.KeyVersion = newVersion;
            meta.UpdatedAt = now;
            meta.UpdatedBy = _deviceId;
            meta.Dirty = true;

            await _store.ReplaceAllInTransactionAsync(meta, reencryptedRecords, ct);
            var newRkFormatted = VaultCrypto.FormatRecoveryKey(newRk);

            decryptedEntries.Sort((a, b) => string.Compare(a.Payload.Title, b.Payload.Title, StringComparison.CurrentCultureIgnoreCase));

            lock (_gate)
            {
                ZeroKeyLocked();
                _vaultKey = newVk;
                _keyVersion = newVersion;
                _entries = decryptedEntries;
            }
            newVk = null!;
            return newRkFormatted;
        }
        finally
        {
            if (oldKek != null) CryptographicOperations.ZeroMemory(oldKek);
            if (oldVk != null) CryptographicOperations.ZeroMemory(oldVk);
            if (newVk != null) CryptographicOperations.ZeroMemory(newVk);
            if (newRk != null) CryptographicOperations.ZeroMemory(newRk);
            if (newKek != null) CryptographicOperations.ZeroMemory(newKek);
        }
    }

    public async Task<VaultEntry> SaveEntryAsync(string? id, VaultPayload payload, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(payload.Title))
            throw new ArgumentException("Naslov zapisa u Sefu je obavezan.", nameof(payload));

        var normalized = payload with
        {
            Title = payload.Title.Trim(),
            Kind = string.IsNullOrWhiteSpace(payload.Kind) ? VaultKinds.Password : payload.Kind.Trim().ToLowerInvariant(),
            Username = payload.Username ?? string.Empty,
            Secret = payload.Secret ?? string.Empty,
            Pin = payload.Pin ?? string.Empty,
            Url = payload.Url ?? string.Empty,
            Notes = payload.Notes ?? string.Empty
        };

        byte[] keyCopy;
        int keyVersion;
        string createdAt;
        var entryId = string.IsNullOrWhiteSpace(id) ? SidroIds.NewManualId() : id;
        var now = SidroTime.UtcNow();

        lock (_gate)
        {
            if (_vaultKey == null)
                throw new InvalidOperationException("Sef je zaključan.");
            keyCopy = (byte[])_vaultKey.Clone();
            keyVersion = _keyVersion;
            var existing = _entries.FirstOrDefault(e => e.Id == entryId);
            createdAt = existing?.CreatedAt ?? now;
        }

        try
        {
            var (cipherB64, nonceB64) = VaultCrypto.EncryptItem(keyCopy, entryId, keyVersion, normalized);
            var rec = new VaultItemCipherRecord
            {
                Id = entryId,
                PayloadEncrypted = cipherB64,
                Nonce = nonceB64,
                KeyVersion = keyVersion,
                CreatedAt = createdAt,
                UpdatedAt = now,
                UpdatedBy = _deviceId,
                IsDeleted = false,
                Dirty = true
            };

            await _store.UpsertItemAsync(rec, ct);

            var entry = new VaultEntry(entryId, normalized, keyVersion, createdAt, now);
            lock (_gate)
            {
                var idx = _entries.FindIndex(e => e.Id == entryId);
                if (idx >= 0) _entries[idx] = entry;
                else _entries.Add(entry);
                _entries.Sort((a, b) => string.Compare(a.Payload.Title, b.Payload.Title, StringComparison.CurrentCultureIgnoreCase));
            }
            return entry;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyCopy);
        }
    }

    public async Task<bool> DeleteEntryAsync(string id, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_vaultKey == null)
                throw new InvalidOperationException("Sef je zaključan.");
        }

        var deleted = await _store.SoftDeleteItemAsync(id, _deviceId, ct);
        if (deleted)
        {
            lock (_gate)
            {
                _entries.RemoveAll(e => e.Id == id);
            }
        }
        return deleted;
    }

    public IReadOnlyList<VaultEntry> Search(string? query)
    {
        lock (_gate)
        {
            if (_vaultKey == null)
                return [];

            if (string.IsNullOrWhiteSpace(query))
                return _entries.ToList();

            var needle = TextFolding.FoldFull(query);
            return _entries.Where(e =>
                TextFolding.FoldFull(e.Payload.Title).Contains(needle, StringComparison.Ordinal) ||
                TextFolding.FoldFull(e.Payload.Username).Contains(needle, StringComparison.Ordinal) ||
                TextFolding.FoldFull(e.Payload.Url).Contains(needle, StringComparison.Ordinal) ||
                TextFolding.FoldFull(e.Payload.Notes).Contains(needle, StringComparison.Ordinal) ||
                TextFolding.FoldFull(e.Payload.Kind).Contains(needle, StringComparison.Ordinal)
            ).ToList();
        }
    }

    /// <summary>
    /// Exports the encrypted vault (.sidrovault JSON) containing ONLY vault_meta and ciphertext vault_items.
    /// </summary>
    public async Task<string> ExportEncryptedAsync(CancellationToken ct = default)
    {
        var meta = await _store.GetMetaAsync(ct)
                   ?? throw new InvalidOperationException("Sef još nije kreiran.");
        var items = await _store.GetItemsAsync(includeDeleted: false, ct);
        var package = new VaultExportPackage(1, SidroTime.UtcNow(), meta, items);
        return JsonSerializer.Serialize(package, ExportJsonOptions);
    }

    /// <summary>
    /// Imports an encrypted .sidrovault file after verifying the master password against the package's meta.
    /// </summary>
    public async Task<int> ImportEncryptedAsync(string json, string masterPassword, CancellationToken ct = default)
    {
        var package = JsonSerializer.Deserialize<VaultExportPackage>(json, ExportJsonOptions)
                      ?? throw new FormatException("Neispravan .sidrovault fajl.");

        if (package.Meta == null || string.IsNullOrWhiteSpace(package.Meta.Salt) || string.IsNullOrWhiteSpace(package.Meta.WrappedVkPassword))
            throw new FormatException("Fajl ne sadrži važeće meta podatke Sefa.");

        var salt = Convert.FromBase64String(package.Meta.Salt);
        var kdfParams = VaultCrypto.ParseKdfParams(package.Meta.KdfParamsJson);
        byte[]? kek = null;
        byte[]? vk = null;

        try
        {
            kek = VaultCrypto.DeriveKek(masterPassword, salt, kdfParams);
            vk = VaultCrypto.UnwrapKey(kek, package.Meta.WrappedVkPassword, VaultCrypto.WrapVkPasswordAad);

            var decrypted = new List<VaultEntry>(package.Items.Count);
            foreach (var rec in package.Items.Where(i => !i.IsDeleted))
            {
                var payload = VaultCrypto.DecryptItem(vk, rec.Id, rec.KeyVersion, rec.PayloadEncrypted, rec.Nonce);
                decrypted.Add(new VaultEntry(rec.Id, payload, rec.KeyVersion, rec.CreatedAt, rec.UpdatedAt));
            }

            await _store.ReplaceAllInTransactionAsync(package.Meta, package.Items, ct);

            decrypted.Sort((a, b) => string.Compare(a.Payload.Title, b.Payload.Title, StringComparison.CurrentCultureIgnoreCase));
            lock (_gate)
            {
                ZeroKeyLocked();
                _vaultKey = vk;
                _keyVersion = package.Meta.KeyVersion;
                _entries = decrypted;
            }
            vk = null!;
            return decrypted.Count;
        }
        finally
        {
            if (kek != null) CryptographicOperations.ZeroMemory(kek);
            if (vk != null) CryptographicOperations.ZeroMemory(vk);
        }
    }

    /// <summary>
    /// Plaintext CSV export — requires re-entering master password to verify owner intent.
    /// </summary>
    public async Task<string> ExportCsvAsync(string confirmMasterPassword, CancellationToken ct = default)
    {
        var meta = await _store.GetMetaAsync(ct)
                   ?? throw new InvalidOperationException("Sef još nije kreiran.");

        var salt = Convert.FromBase64String(meta.Salt);
        var kdfParams = VaultCrypto.ParseKdfParams(meta.KdfParamsJson);
        byte[]? kek = null;
        byte[]? vk = null;

        try
        {
            kek = VaultCrypto.DeriveKek(confirmMasterPassword, salt, kdfParams);
            vk = VaultCrypto.UnwrapKey(kek, meta.WrappedVkPassword, VaultCrypto.WrapVkPasswordAad);

            var cipherItems = await _store.GetItemsAsync(includeDeleted: false, ct);
            var sb = new StringBuilder();
            sb.AppendLine("title,kind,username,secret,pin,url,notes");

            foreach (var rec in cipherItems)
            {
                var p = VaultCrypto.DecryptItem(vk, rec.Id, rec.KeyVersion, rec.PayloadEncrypted, rec.Nonce);
                sb.Append(CsvEscape(p.Title)).Append(',')
                  .Append(CsvEscape(p.Kind)).Append(',')
                  .Append(CsvEscape(p.Username)).Append(',')
                  .Append(CsvEscape(p.Secret)).Append(',')
                  .Append(CsvEscape(p.Pin)).Append(',')
                  .Append(CsvEscape(p.Url)).Append(',')
                  .AppendLine(CsvEscape(p.Notes));
            }

            return sb.ToString();
        }
        finally
        {
            if (kek != null) CryptographicOperations.ZeroMemory(kek);
            if (vk != null) CryptographicOperations.ZeroMemory(vk);
        }
    }

    private static string CsvEscape(string? val)
    {
        if (string.IsNullOrEmpty(val)) return "\"\"";
        return "\"" + val.Replace("\"", "\"\"") + "\"";
    }

    private void ZeroKeyLocked()
    {
        if (_vaultKey != null)
        {
            CryptographicOperations.ZeroMemory(_vaultKey);
            _vaultKey = null;
        }
    }

    public void Dispose()
    {
        Lock();
    }
}
