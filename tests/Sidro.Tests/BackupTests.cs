using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sidro.Api.Services;
using Sidro.Data;
using Sidro.Data.Models;
using Sidro.Vault;

namespace Sidro.Tests;

public class BackupTests
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    [Fact]
    public async Task AC18_BackupRestoredIntoEmptyInstallPreservesItemsSearchAndVault()
    {
        await using var sourceHost = await SidroTestHost.CreateAsync();

        // 1. Seed items + Bosnian FTS search targets + Vault entry in source installation
        await sourceHost.Client.PostAsJsonAsync("/api/items", new { rawLine = "Plati račun Elektroprivreda #računi @sutra !1" });
        await sourceHost.Client.PostAsJsonAsync("/api/items", new { rawLine = "Pozovi Đorđevića oko ugovora #posao" });
        await sourceHost.Client.PostAsJsonAsync("/api/items", new { title = "Arhiviraj potvrdu", body = "Specifična riječ rezervnakopija42" });

        // Initialize Sef and store a secret entry in sidro-vault.db
        var vaultStore = sourceHost.App.Services.GetRequiredService<VaultStore>();
        using (var vs = new VaultSession(vaultStore, "laptop"))
        {
            await vs.CreateVaultAsync("BackupSefLozinka!99");
            await vs.SaveEntryAsync(null, new VaultPayload(
                "Hetzner Root", VaultKinds.Password, "admin", "HetznerTajna!77", "", "https://hetzner.com", ""));
        }

        // 2. Run backup via POST /api/backup
        var backupRes = await sourceHost.Client.PostAsync("/api/backup", null);
        Assert.Equal(HttpStatusCode.OK, backupRes.StatusCode);
        var backupJson = await backupRes.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        var snapshotId = backupJson.GetProperty("snapshot").GetProperty("id").GetString()!;
        Assert.True(backupJson.GetProperty("snapshot").GetProperty("hasVaultDb").GetBoolean());

        // Also verify readable ZIP export via GET /api/export
        var exportRes = await sourceHost.Client.GetAsync("/api/export");
        Assert.Equal(HttpStatusCode.OK, exportRes.StatusCode);
        var zipBytes = await exportRes.Content.ReadAsByteArrayAsync();
        using (var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read))
        {
            var itemsEntry = zip.GetEntry("items.json");
            Assert.NotNull(itemsEntry);
            using var reader = new StreamReader(itemsEntry!.Open());
            var jsonText = await reader.ReadToEndAsync();
            Assert.Contains("Elektroprivreda", jsonText);
            Assert.Contains("Đorđevića", jsonText);
        }

        // 3. Restore snapshot into a BRAND NEW empty directory
        var backupRoot = Path.Combine(sourceHost.TempDir, "backups");
        var freshDir = Path.Combine(Path.GetTempPath(), "sidro_restore_target_" + Guid.NewGuid().ToString("N"));
        try
        {
            var restored = await BackupService.RestoreSnapshotToDirectoryAsync(backupRoot, snapshotId, freshDir);
            Assert.Equal(3, restored.ItemsCount);
            Assert.True(restored.VaultRestored);

            // 4. Open restored sidro.db and verify item count AND FTS5 search results match!
            var services = new ServiceCollection();
            services.AddSidroData(new SidroDataOptions { DataDirectory = freshDir });
            await using var sp = services.BuildServiceProvider();
            using (var scope = sp.CreateScope())
            {
                var repo = scope.ServiceProvider.GetRequiredService<ItemRepository>();

                var all = await repo.SearchAsync(new ItemQueryFilter(Limit: 50));
                Assert.Equal(3, all.TotalCount);

                var hitRacun = await repo.SearchAsync(new ItemQueryFilter(Query: "racun"));
                Assert.Single(hitRacun.Items);
                Assert.Contains("Elektroprivreda", hitRacun.Items[0].Title);

                var hitDordevic = await repo.SearchAsync(new ItemQueryFilter(Query: "dordevic"));
                Assert.Single(hitDordevic.Items);

                var hitBody = await repo.SearchAsync(new ItemQueryFilter(Query: "rezervnakopija42"));
                Assert.Single(hitBody.Items);
            }

            // 5. Unlock restored sidro-vault.db and verify secret survived intact!
            var restoredVaultStore = new VaultStore(new VaultOptions
            {
                VaultDbPath = Path.Combine(freshDir, "sidro-vault.db"),
                DeviceId = "restored"
            });
            using var restoredSession = new VaultSession(restoredVaultStore, "restored");
            await restoredSession.UnlockAsync("BackupSefLozinka!99");
            Assert.Single(restoredSession.Entries);
            Assert.Equal("HetznerTajna!77", restoredSession.Entries[0].Payload.Secret);
        }
        finally
        {
            try { Directory.Delete(freshDir, recursive: true); } catch { /* ignore */ }
        }
    }
}
