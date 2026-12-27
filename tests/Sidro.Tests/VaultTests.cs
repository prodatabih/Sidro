using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sidro.Vault;

namespace Sidro.Tests;

public class VaultTests
{
    private static (string TempDir, VaultStore Store, VaultSession Session) CreateTempVault()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sidro_vault_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "sidro-vault.db");
        var store = new VaultStore(new VaultOptions { VaultDbPath = dbPath, DeviceId = "test-laptop" });
        var session = new VaultSession(store, "test-laptop");
        return (dir, store, session);
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task AC09_VaultDatabaseContainsZeroPlaintextFields()
    {
        var (dir, store, session) = CreateTempVault();
        try
        {
            await session.CreateVaultAsync("JakaMasterLozinka!2026");

            const string title = "UniCreditPoslovniRacun";
            const string username = "zikret.tajni@example.ba";
            const string secret = "SuperTajnaLozinka#998877";
            const string pin = "482910";
            const string url = "https://ebanking.unicredit-tajni.ba";
            const string notes = "NapomenaZaSefBezCitljivogTeksta";

            await session.SaveEntryAsync(null, new VaultPayload(
                title, VaultKinds.Password, username, secret, pin, url, notes));
            session.Lock();

            // Read ALL bytes of sidro-vault.db (and WAL/SHM if present)
            var allBytes = new List<byte>();
            foreach (var file in Directory.GetFiles(dir, "sidro-vault.db*"))
            {
                allBytes.AddRange(await File.ReadAllBytesAsync(file));
            }
            var rawAscii = Encoding.UTF8.GetString(allBytes.ToArray());

            Assert.DoesNotContain(title, rawAscii, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(username, rawAscii, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secret, rawAscii, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(pin, rawAscii, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(url, rawAscii, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(notes, rawAscii, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            session.Dispose();
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task AC10_WrongPasswordRejected_PasswordChangeDoesNotTouchItems_RecoveryAndRotationWork()
    {
        var (dir, store, session) = CreateTempVault();
        try
        {
            var rk = await session.CreateVaultAsync("PrvaMasterLozinka!1");
            await session.SaveEntryAsync(null, new VaultPayload(
                "Raiffeisen", VaultKinds.Card, "4111-xxxx", "TajnaKartica123", "1234", "https://rbbh.ba", "Glavna"));
            await session.SaveEntryAsync(null, new VaultPayload(
                "Gmail", VaultKinds.Password, "korisnik@gmail.com", "MailTajna!456", "", "https://mail.google.com", ""));

            // Snapshot exact ciphertext rows BEFORE password change
            var beforeItems = await store.GetItemsAsync(includeDeleted: true);
            Assert.Equal(2, beforeItems.Count);

            session.Lock();

            // 1. Wrong password must fail immediately
            await Assert.ThrowsAnyAsync<CryptographicException>(() => session.UnlockAsync("PogresnaLozinka123"));
            Assert.False(session.IsUnlocked);

            // 2. Change master password — MUST NOT modify any row in vault_items
            await session.ChangeMasterPasswordAsync("PrvaMasterLozinka!1", "DrugaMasterLozinka!2");

            var afterPasswordChangeItems = await store.GetItemsAsync(includeDeleted: true);
            Assert.Equal(beforeItems.Count, afterPasswordChangeItems.Count);
            for (var i = 0; i < beforeItems.Count; i++)
            {
                Assert.Equal(beforeItems[i].Id, afterPasswordChangeItems[i].Id);
                Assert.Equal(beforeItems[i].PayloadEncrypted, afterPasswordChangeItems[i].PayloadEncrypted);
                Assert.Equal(beforeItems[i].Nonce, afterPasswordChangeItems[i].Nonce);
                Assert.Equal(beforeItems[i].KeyVersion, afterPasswordChangeItems[i].KeyVersion);
                Assert.Equal(beforeItems[i].UpdatedAt, afterPasswordChangeItems[i].UpdatedAt);
            }

            // Old password rejected, new password unlocks
            await Assert.ThrowsAnyAsync<CryptographicException>(() => session.UnlockAsync("PrvaMasterLozinka!1"));
            await session.UnlockAsync("DrugaMasterLozinka!2");
            Assert.Equal(2, session.Entries.Count);
            Assert.Contains(session.Entries, e => e.Payload.Secret == "TajnaKartica123");

            // 3. Recovery via RK resets master password and keeps all entries readable
            session.Lock();
            await session.RecoverWithRecoveryKeyAsync(rk, "OporavljenaLozinka!3");
            Assert.True(session.IsUnlocked);
            Assert.Equal(2, session.Entries.Count);

            session.Lock();
            await session.UnlockAsync("OporavljenaLozinka!3");
            Assert.Contains(session.Entries, e => e.Payload.Secret == "MailTajna!456");

            // 4. Key rotation increments key_version and re-encrypts every item
            var newRk = await session.RotateVaultKeyAsync("OporavljenaLozinka!3");
            Assert.NotEqual(rk, newRk);
            Assert.Equal(2, session.KeyVersion);

            var rotatedItems = await store.GetItemsAsync();
            Assert.All(rotatedItems, r => Assert.Equal(2, r.KeyVersion));
            Assert.NotEqual(beforeItems[0].PayloadEncrypted, rotatedItems[0].PayloadEncrypted);

            // 5. Encrypted export/import & CSV export password guard
            var exportedJson = await session.ExportEncryptedAsync();
            Assert.DoesNotContain("TajnaKartica123", exportedJson);

            await Assert.ThrowsAnyAsync<CryptographicException>(() => session.ExportCsvAsync("Pogresna"));
            var csv = await session.ExportCsvAsync("OporavljenaLozinka!3");
            Assert.Contains("TajnaKartica123", csv);
        }
        finally
        {
            session.Dispose();
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task AC11_NetAndBrowserWebCryptoAreFullyInteroperable()
    {
        var vk = VaultCrypto.GenerateRandomBytes(32);
        var vkB64 = Convert.ToBase64String(vk);
        const string itemId = "019b1234-5678-7abc-9def-0123456789ab";
        const int keyVersion = 1;

        var original = new VaultPayload(
            Title: "BH Telecom Račun Đorđević",
            Kind: VaultKinds.Password,
            Username: "korisnik@bih.net.ba",
            Secret: "Čćžšđ!@#987654321",
            Pin: "9876",
            Url: "https://moj.bhtelecom.ba",
            Notes: "Kriptovano u .NET i WebCrypto");

        // 1. Encrypt in .NET -> decrypt in Node.js WebCrypto (crypto.subtle)
        var (netCipherB64, netNonceB64) = VaultCrypto.EncryptItem(vk, itemId, keyVersion, original);

        // Verify AAD binds ciphertext to (itemId | keyVersion): moving to another ID must fail!
        Assert.Throws<AuthenticationTagMismatchException>(() =>
            VaultCrypto.DecryptItem(vk, "different-item-id", keyVersion, netCipherB64, netNonceB64));
        Assert.Throws<AuthenticationTagMismatchException>(() =>
            VaultCrypto.DecryptItem(vk, itemId, keyVersion + 1, netCipherB64, netNonceB64));

        var nodeScript = """
            const { webcrypto } = require('node:crypto');
            const subtle = webcrypto.subtle;

            (async () => {
              const input = JSON.parse(process.argv[1]);
              const keyBytes = Buffer.from(input.vkB64, 'base64');
              const key = await subtle.importKey('raw', keyBytes, { name: 'AES-GCM' }, false, ['encrypt', 'decrypt']);
              const aad = Buffer.from(`${input.itemId}|${input.keyVersion}`, 'utf8');

              // Decrypt .NET ciphertext using browser WebCrypto SubtleCrypto API
              const ptBuf = await subtle.decrypt(
                { name: 'AES-GCM', iv: Buffer.from(input.netNonceB64, 'base64'), additionalData: aad, tagLength: 128 },
                key,
                Buffer.from(input.netCipherB64, 'base64')
              );
              const decryptedFromNet = JSON.parse(Buffer.from(ptBuf).toString('utf8'));

              // Encrypt a fresh payload in WebCrypto SubtleCrypto for .NET to decrypt
              const webPayload = {
                title: 'Kreirano u WebCrypto (PWA) ČĆŽŠĐ',
                kind: 'pin',
                username: 'kartica-01',
                secret: 'WebCryptoSecret#42',
                pin: '7744',
                url: 'https://sef.sidro.local',
                notes: 'Kratka napomena'
              };
              const webNonce = webcrypto.getRandomValues(new Uint8Array(12));
              const webCipherBuf = await subtle.encrypt(
                { name: 'AES-GCM', iv: webNonce, additionalData: aad, tagLength: 128 },
                key,
                Buffer.from(JSON.stringify(webPayload), 'utf8')
              );

              console.log(JSON.stringify({
                decryptedFromNet,
                webCipherB64: Buffer.from(webCipherBuf).toString('base64'),
                webNonceB64: Buffer.from(webNonce).toString('base64')
              }));
            })().catch(err => { console.error(err); process.exit(1); });
            """;

        var argJson = JsonSerializer.Serialize(new { vkB64, itemId, keyVersion, netCipherB64, netNonceB64 });
        var psi = new ProcessStartInfo("node")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(nodeScript);
        psi.ArgumentList.Add(argJson);

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        Assert.True(proc.ExitCode == 0, $"Node WebCrypto script failed: {stderr}");

        var output = JsonSerializer.Deserialize<JsonElement>(stdout);
        var decryptedFromNet = output.GetProperty("decryptedFromNet");
        Assert.Equal(original.Title, decryptedFromNet.GetProperty("title").GetString());
        Assert.Equal(original.Secret, decryptedFromNet.GetProperty("secret").GetString());
        Assert.Equal(original.Pin, decryptedFromNet.GetProperty("pin").GetString());

        // 2. Decrypt WebCrypto ciphertext in .NET
        var webCipherB64 = output.GetProperty("webCipherB64").GetString()!;
        var webNonceB64 = output.GetProperty("webNonceB64").GetString()!;
        var decryptedInNet = VaultCrypto.DecryptItem(vk, itemId, keyVersion, webCipherB64, webNonceB64);

        Assert.Equal("Kreirano u WebCrypto (PWA) ČĆŽŠĐ", decryptedInNet.Title);
        Assert.Equal("pin", decryptedInNet.Kind);
        Assert.Equal("WebCryptoSecret#42", decryptedInNet.Secret);
        Assert.Equal("7744", decryptedInNet.Pin);
    }

    [Fact]
    public async Task AC11_Argon2idKdfMatchesHashWasmForUtf8AndLegacyUtf16Le()
    {
        const string password = "TajnaSefLozinka!Čćžšđ2026";
        var salt = VaultCrypto.GenerateRandomBytes(VaultCrypto.SaltSizeBytes);
        var kdfParams = new VaultKdfParams(M: 8192, T: 2, P: 1);

        var netUtf8Hex = Convert.ToHexString(VaultCrypto.DeriveKek(password, salt, kdfParams)).ToLowerInvariant();
        var netUtf16Hex = Convert.ToHexString(VaultCrypto.DeriveKekLegacyUtf16Le(password, salt, kdfParams)).ToLowerInvariant();

        // Also confirm UnwrapKeyWithPassword handles BOTH UTF-8 and legacy UTF-16LE wrapped VK
        var vk = VaultCrypto.GenerateRandomBytes(32);
        var wrappedUtf8 = VaultCrypto.WrapKey(VaultCrypto.DeriveKek(password, salt, kdfParams), vk, VaultCrypto.WrapVkPasswordAad);
        var wrappedLegacy = VaultCrypto.WrapKey(VaultCrypto.DeriveKekLegacyUtf16Le(password, salt, kdfParams), vk, VaultCrypto.WrapVkPasswordAad);

        Assert.Equal(vk, VaultCrypto.UnwrapKeyWithPassword(password, salt, wrappedUtf8, kdfParams));
        Assert.Equal(vk, VaultCrypto.UnwrapKeyWithPassword(password, salt, wrappedLegacy, kdfParams));

        var hashWasmPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "sidro-web", "node_modules", "hash-wasm"));
        if (!Directory.Exists(hashWasmPath))
            return;

        var nodeScript = """
            const { argon2id } = require(process.argv[1]);
            const input = JSON.parse(process.argv[2]);
            const salt = Buffer.from(input.saltB64, 'base64');
            function utf16leBytes(str) {
              const out = new Uint8Array(str.length * 2);
              for (let i = 0; i < str.length; i++) {
                const c = str.charCodeAt(i);
                out[i * 2] = c & 0xff;
                out[i * 2 + 1] = c >>> 8;
              }
              return out;
            }
            (async () => {
              const utf8Hex = await argon2id({
                password: new TextEncoder().encode(input.password),
                salt,
                parallelism: input.p,
                iterations: input.t,
                memorySize: input.m,
                hashLength: 32,
                outputType: 'hex'
              });
              const utf16Hex = await argon2id({
                password: utf16leBytes(input.password),
                salt,
                parallelism: input.p,
                iterations: input.t,
                memorySize: input.m,
                hashLength: 32,
                outputType: 'hex'
              });
              console.log(JSON.stringify({ utf8Hex, utf16Hex }));
            })().catch(e => { console.error(e); process.exit(1); });
            """;

        var psi = new ProcessStartInfo("node")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(nodeScript);
        psi.ArgumentList.Add(hashWasmPath);
        psi.ArgumentList.Add(JsonSerializer.Serialize(new
        {
            password,
            saltB64 = Convert.ToBase64String(salt),
            m = kdfParams.M,
            t = kdfParams.T,
            p = kdfParams.P
        }));

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        Assert.True(proc.ExitCode == 0, $"hash-wasm KDF check failed: {stderr}");
        var doc = JsonSerializer.Deserialize<JsonElement>(stdout);
        Assert.Equal(netUtf8Hex, doc.GetProperty("utf8Hex").GetString());
        Assert.Equal(netUtf16Hex, doc.GetProperty("utf16Hex").GetString());
    }

    [Fact]
    public async Task AC12_UnlockWith500EntriesCompletesUnder2Seconds()
    {
        var (dir, store, session) = CreateTempVault();
        try
        {
            const string pwd = "BrzinaTestLozinka!2026";
            await session.CreateVaultAsync(pwd);

            // Bulk-insert 500 encrypted entries directly in one transaction
            var meta = (await store.GetMetaAsync())!;
            var kek = VaultCrypto.DeriveKek(pwd, Convert.FromBase64String(meta.Salt), VaultCrypto.ParseKdfParams(meta.KdfParamsJson));
            var vk = VaultCrypto.UnwrapKey(kek, meta.WrappedVkPassword, VaultCrypto.WrapVkPasswordAad);

            var records = new List<VaultItemCipherRecord>(500);
            var now = DateTimeOffset.UtcNow.ToString("O");
            for (var i = 0; i < 500; i++)
            {
                var id = $"vault-item-{i:D4}";
                var payload = new VaultPayload(
                    $"Servis #{i:D4}",
                    VaultKinds.Password,
                    $"user{i}@example.com",
                    $"Secret-{i}-!@#",
                    $"{i % 10000:D4}",
                    $"https://service{i}.example.com",
                    "Napomena");
                var (cipher, nonce) = VaultCrypto.EncryptItem(vk, id, 1, payload);
                records.Add(new VaultItemCipherRecord
                {
                    Id = id,
                    PayloadEncrypted = cipher,
                    Nonce = nonce,
                    KeyVersion = 1,
                    CreatedAt = now,
                    UpdatedAt = now,
                    UpdatedBy = "test",
                    IsDeleted = false,
                    Dirty = false
                });
            }

            await store.ReplaceAllInTransactionAsync(meta, records);
            session.Lock();

            // Measure full UnlockAsync (Argon2id 64 MiB + AES-GCM decrypt of 500 items)
            var sw = Stopwatch.StartNew();
            await session.UnlockAsync(pwd);
            sw.Stop();

            Assert.Equal(500, session.Entries.Count);
            Assert.True(sw.ElapsedMilliseconds < 2000,
                $"Otključavanje Sefa sa 500 zapisa trajalo {sw.ElapsedMilliseconds} ms (limit 2000 ms).");
        }
        finally
        {
            session.Dispose();
            Cleanup(dir);
        }
    }
}
