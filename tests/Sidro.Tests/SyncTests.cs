using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sidro.Api.Security;
using Sidro.Api.Services;
using Sidro.Core;
using Sidro.Core.Entities;
using Sidro.Data;
using Sidro.Data.Models;

namespace Sidro.Tests;

public class SyncTests
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private static async Task<string> PairDeviceAsync(SidroTestHost server, string name)
    {
        var res = await server.Client.PostAsJsonAsync("/api/devices/pair", new { name, platform = "desktop" });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        return body.GetProperty("deviceToken").GetString()!;
    }

    private static async Task<SyncRunSummary> SyncDeviceAsync(SidroTestHost deviceHost, SidroTestHost serverHost, string deviceToken)
    {
        using var scope = deviceHost.App.Services.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<SyncClientService>();
        return await client.SyncOnceAsync(serverHost.UnauthenticatedClient, deviceToken);
    }

    private static async Task<Dictionary<string, (string Title, string StatusId, int Priority, bool IsDeleted)>> SnapshotItemsAsync(SidroTestHost host)
    {
        using var scope = host.App.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SidroDbContext>();
        var items = await db.Items.AsNoTracking().ToListAsync();
        return items.ToDictionary(i => i.Id, i => (i.Title, i.StatusId, i.Priority, i.IsDeleted));
    }

    [Fact]
    public async Task AC06_Offline50ChangesAndClockSkewConvergeToIdenticalDatabases()
    {
        await using var server = await SidroTestHost.CreateAsync();
        await using var deviceA = await SidroTestHost.CreateAsync();
        await using var deviceB = await SidroTestHost.CreateAsync();

        var tokenA = await PairDeviceAsync(server, "Laptop A");
        var tokenB = await PairDeviceAsync(server, "Laptop B");

        // Initial baseline sync
        await SyncDeviceAsync(deviceA, server, tokenA);
        await SyncDeviceAsync(deviceB, server, tokenB);

        // Device A goes OFFLINE and makes 50 changes (creates, updates, soft-deletes)
        var createdIdsA = new List<string>();
        for (var i = 1; i <= 40; i++)
        {
            var res = await deviceA.Client.PostAsJsonAsync("/api/items", new
            {
                title = $"Offline zadatak A-{i:D2}",
                priority = (i % 3) + 1
            });
            var item = (await res.Content.ReadFromJsonAsync<ItemDetailDto>(JsonOpts))!;
            createdIdsA.Add(item.Id);
        }

        // 5 edits on A (with clock skewed +1 day into the FUTURE!)
        using (var scope = deviceA.App.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SidroDbContext>();
            var futureIso = DateTimeOffset.UtcNow.AddDays(1).ToString("O");
            for (var i = 0; i < 5; i++)
            {
                var item = await db.Items.FirstAsync(x => x.Id == createdIdsA[i]);
                item.Title = $"Buduci sat A-{i:D2}";
                item.UpdatedAt = futureIso;
                item.Dirty = true;
            }
            // 5 soft-deletes on A (with clock skewed -1 day into the PAST!)
            var pastIso = DateTimeOffset.UtcNow.AddDays(-1).ToString("O");
            for (var i = 5; i < 10; i++)
            {
                var item = await db.Items.FirstAsync(x => x.Id == createdIdsA[i]);
                item.IsDeleted = true;
                item.UpdatedAt = pastIso;
                item.Dirty = true;
            }
            await db.SaveChangesAsync();
        }

        // Meanwhile Device B creates items and syncs with Server
        for (var i = 1; i <= 10; i++)
        {
            await deviceB.Client.PostAsJsonAsync("/api/items", new { title = $"Online zadatak B-{i:D2}" });
        }
        await SyncDeviceAsync(deviceB, server, tokenB);

        // Device A comes back online and syncs; then B syncs
        var sumA = await SyncDeviceAsync(deviceA, server, tokenA);
        Assert.True(sumA.PushedAccepted >= 40);
        Assert.True(sumA.PulledApplied >= 10);

        var sumB = await SyncDeviceAsync(deviceB, server, tokenB);
        Assert.True(sumB.PulledApplied >= 40);

        // Verify Device A and Device B databases are 100% identical!
        var snapA = await SnapshotItemsAsync(deviceA);
        var snapB = await SnapshotItemsAsync(deviceB);
        var snapServer = await SnapshotItemsAsync(server);

        Assert.Equal(50, snapServer.Count);
        Assert.Equal(snapServer.Count, snapA.Count);
        Assert.Equal(snapServer.Count, snapB.Count);

        foreach (var (id, expected) in snapServer)
        {
            Assert.Equal(expected, snapA[id]);
            Assert.Equal(expected, snapB[id]);
        }

        // Verify FTS5 search works on Device B for an item originally created offline on Device A!
        var searchOnB = await deviceB.Client.GetFromJsonAsync<PagedResult<ItemListEntryDto>>("/api/items?q=Buduci", JsonOpts);
        Assert.Equal(5, searchOnB!.TotalCount);
    }

    [Fact]
    public async Task AC07_ConcurrentEditCreatesConflictLogAndCanBeRestored()
    {
        await using var server = await SidroTestHost.CreateAsync();
        await using var deviceA = await SidroTestHost.CreateAsync();
        await using var deviceB = await SidroTestHost.CreateAsync();

        var tokenA = await PairDeviceAsync(server, "Laptop A");
        var tokenB = await PairDeviceAsync(server, "Laptop B");

        // Create shared item on A and sync to both
        var createRes = await deviceA.Client.PostAsJsonAsync("/api/items", new { title = "Početni naslov" });
        var shared = (await createRes.Content.ReadFromJsonAsync<ItemDetailDto>(JsonOpts))!;

        await SyncDeviceAsync(deviceA, server, tokenA);
        await SyncDeviceAsync(deviceB, server, tokenB);

        // Both devices edit the SAME item offline!
        // Device A edits with an OLDER timestamp (will lose)
        using (var scopeA = deviceA.App.Services.CreateScope())
        {
            var dbA = scopeA.ServiceProvider.GetRequiredService<SidroDbContext>();
            var rowA = await dbA.Items.FirstAsync(x => x.Id == shared.Id);
            rowA.Title = "Verzija sa Laptopa A (starija)";
            rowA.UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(-30).ToString("O");
            rowA.Dirty = true;
            await dbA.SaveChangesAsync();
        }

        // Device B edits with a NEWER timestamp (will win)
        using (var scopeB = deviceB.App.Services.CreateScope())
        {
            var dbB = scopeB.ServiceProvider.GetRequiredService<SidroDbContext>();
            var rowB = await dbB.Items.FirstAsync(x => x.Id == shared.Id);
            rowB.Title = "Verzija sa Laptopa B (novija)";
            rowB.UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(-5).ToString("O");
            rowB.Dirty = true;
            await dbB.SaveChangesAsync();
        }

        // B pushes first -> accepted; A pushes second -> superseded + recorded in conflict_log!
        await SyncDeviceAsync(deviceB, server, tokenB);
        var sumA = await SyncDeviceAsync(deviceA, server, tokenA);
        Assert.Equal(1, sumA.PushedSuperseded);

        // Device A now has B's winning version
        var afterConflictA = (await deviceA.Client.GetFromJsonAsync<ItemDetailDto>($"/api/items/{shared.Id}", JsonOpts))!;
        Assert.Equal("Verzija sa Laptopa B (novija)", afterConflictA.Title);

        // Conflict is logged on server with A's losing version preserved
        var conflicts = (await server.Client.GetFromJsonAsync<List<ConflictDto>>("/api/sync/conflicts", JsonOpts))!;
        var conflict = Assert.Single(conflicts);
        Assert.Equal(shared.Id, conflict.RowId);
        Assert.Contains("Verzija sa Laptopa A (starija)", conflict.LoserJson);

        // Restore losing version in 1 click -> propagates to both A and B on next sync!
        var restoreRes = await server.Client.PostAsync($"/api/sync/conflicts/{conflict.Id}/restore", null);
        Assert.Equal(HttpStatusCode.OK, restoreRes.StatusCode);

        await SyncDeviceAsync(deviceA, server, tokenA);
        await SyncDeviceAsync(deviceB, server, tokenB);

        var finalA = (await deviceA.Client.GetFromJsonAsync<ItemDetailDto>($"/api/items/{shared.Id}", JsonOpts))!;
        var finalB = (await deviceB.Client.GetFromJsonAsync<ItemDetailDto>($"/api/items/{shared.Id}", JsonOpts))!;
        Assert.Equal("Verzija sa Laptopa A (starija)", finalA.Title);
        Assert.Equal("Verzija sa Laptopa A (starija)", finalB.Title);
    }

    [Fact]
    public async Task BlobsSync_RejectsWrongSha256With422AndTransfersValidBlob()
    {
        await using var server = await SidroTestHost.CreateAsync();

        var data = Encoding.UTF8.GetBytes("%PDF-1.4 Testni dokument za sinhronizaciju priloga");
        var validSha = Convert.ToHexStringLower(SHA256.HashData(data));
        var wrongSha = new string('a', 64);

        // Wrong hash -> 422 Unprocessable Entity
        var badPut = await server.Client.PutAsync($"/api/blobs/{wrongSha}", new ByteArrayContent(data));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badPut.StatusCode);

        // Valid hash -> 201 Created, then HEAD 200 & GET exact bytes
        var okPut = await server.Client.PutAsync($"/api/blobs/{validSha}", new ByteArrayContent(data));
        Assert.Equal(HttpStatusCode.Created, okPut.StatusCode);

        using var headReq = new HttpRequestMessage(HttpMethod.Head, $"/api/blobs/{validSha}");
        var headRes = await server.Client.SendAsync(headReq);
        Assert.Equal(HttpStatusCode.OK, headRes.StatusCode);

        var downloaded = await server.Client.GetByteArrayAsync($"/api/blobs/{validSha}");
        Assert.Equal(data, downloaded);
    }

    [Fact]
    public async Task ServerAuth_Argon2idPasswordLoginAndRateLimitAndSchema409()
    {
        ServerAccountService.ResetRateLimitsForTests();
        await using var server = await SidroTestHost.CreateAsync();

        // Configure server account password
        var cfgRes = await server.Client.PostAsJsonAsync("/api/auth/account-password", new { password = "ServerLozinka!2026" });
        Assert.Equal(HttpStatusCode.OK, cfgRes.StatusCode);

        // Valid login sets HttpOnly cookie and grants /api/auth/me access
        var loginRes = await server.UnauthenticatedClient.PostAsJsonAsync("/api/auth/login", new { password = "ServerLozinka!2026" });
        Assert.Equal(HttpStatusCode.OK, loginRes.StatusCode);
        Assert.True(loginRes.Headers.TryGetValues("Set-Cookie", out var cookies));
        Assert.Contains(cookies, c => c.Contains("sidro_session=") && c.Contains("httponly", StringComparison.OrdinalIgnoreCase));

        // 5 wrong passwords -> 401, then 6th -> 429 Too Many Requests
        for (var i = 0; i < 5; i++)
        {
            var bad = await server.UnauthenticatedClient.PostAsJsonAsync("/api/auth/login", new { password = "Pogresna" });
            Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        }
        var limited = await server.UnauthenticatedClient.PostAsJsonAsync("/api/auth/login", new { password = "ServerLozinka!2026" });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        // Schema mismatch returns 409 Conflict
        var mismatch = await server.Client.GetAsync("/api/sync/pull?since=0&schemaVersion=999");
        Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
    }

    [Fact]
    public async Task WebServerMutations_ClosingTaskOnWebAndCreatingSubtaskOnLaptopBothSync()
    {
        await using var server = await SidroTestHost.CreateAsync();
        await using var laptop = await SidroTestHost.CreateAsync();

        var token = await PairDeviceAsync(server, "Laptop");

        // 1. Laptop creates two tasks and syncs them to server
        var t1Res = await laptop.Client.PostAsJsonAsync("/api/items", new { title = "Plati struju" });
        var t1 = (await t1Res.Content.ReadFromJsonAsync<ItemDetailDto>(JsonOpts))!;

        var t2Res = await laptop.Client.PostAsJsonAsync("/api/items", new { title = "Pripremi izvještaj" });
        var t2 = (await t2Res.Content.ReadFromJsonAsync<ItemDetailDto>(JsonOpts))!;

        await SyncDeviceAsync(laptop, server, token);

        // 2. Directly on the Web server: user marks t1 as Završeno and creates a brand-new web task
        var closeRes = await server.Client.PatchAsJsonAsync($"/api/items/{t1.Id}", new { statusId = SidroIds.StatusDone });
        Assert.Equal(HttpStatusCode.OK, closeRes.StatusCode);

        var webNewRes = await server.Client.PostAsJsonAsync("/api/items", new { title = "Dodano sa mobitela" });
        Assert.Equal(HttpStatusCode.Created, webNewRes.StatusCode);
        var webNew = (await webNewRes.Content.ReadFromJsonAsync<ItemDetailDto>(JsonOpts))!;

        // 3. Meanwhile on the laptop: user adds a subtask under t2
        var subRes = await laptop.Client.PostAsJsonAsync("/api/items", new { title = "Provjeri tabelu", parentId = t2.Id });
        Assert.Equal(HttpStatusCode.Created, subRes.StatusCode);
        var sub = (await subRes.Content.ReadFromJsonAsync<ItemDetailDto>(JsonOpts))!;

        // 4. Laptop syncs -> must push subtask AND pull closed t1 + newly created web task!
        var summary = await SyncDeviceAsync(laptop, server, token);
        Assert.True(summary.PushedAccepted >= 1);
        Assert.True(summary.PulledApplied >= 2);

        // Verify t1 is closed on laptop
        var t1Laptop = (await laptop.Client.GetFromJsonAsync<ItemDetailDto>($"/api/items/{t1.Id}", JsonOpts))!;
        Assert.Equal(SidroIds.StatusDone, t1Laptop.StatusId);
        Assert.True(t1Laptop.IsClosed);

        // Verify web-created item arrived on laptop and is searchable via FTS5
        var webNewLaptop = (await laptop.Client.GetFromJsonAsync<ItemDetailDto>($"/api/items/{webNew.Id}", JsonOpts))!;
        Assert.Equal("Dodano sa mobitela", webNewLaptop.Title);
        var fts = await laptop.Client.GetFromJsonAsync<PagedResult<ItemListEntryDto>>("/api/items?q=mobitela", JsonOpts);
        Assert.Equal(1, fts!.TotalCount);

        // Verify laptop subtask arrived on server
        var t2Server = (await server.Client.GetFromJsonAsync<ItemDetailDto>($"/api/items/{t2.Id}", JsonOpts))!;
        Assert.Contains(t2Server.Subtasks, s => s.Id == sub.Id && s.Title == "Provjeri tabelu");
    }

    [Fact]
    public async Task WebServerMutation_DetectsConflictWithOlderOfflineLaptopEdit()
    {
        await using var server = await SidroTestHost.CreateAsync();
        await using var laptop = await SidroTestHost.CreateAsync();

        var token = await PairDeviceAsync(server, "Laptop");

        var createRes = await laptop.Client.PostAsJsonAsync("/api/items", new { title = "Ugovor" });
        var shared = (await createRes.Content.ReadFromJsonAsync<ItemDetailDto>(JsonOpts))!;
        await SyncDeviceAsync(laptop, server, token);

        // Laptop edits offline with an OLDER timestamp
        using (var scope = laptop.App.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SidroDbContext>();
            var row = await db.Items.FirstAsync(x => x.Id == shared.Id);
            row.Title = "Ugovor (starija izmjena sa laptopa)";
            row.UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(-30).ToString("O");
            row.Dirty = true;
            await db.SaveChangesAsync();
        }

        // Web closes the same item directly on the server with a NEWER timestamp
        var closeRes = await server.Client.PatchAsJsonAsync($"/api/items/{shared.Id}", new { statusId = SidroIds.StatusDone });
        Assert.Equal(HttpStatusCode.OK, closeRes.StatusCode);

        // Laptop syncs: server promotes web edit first -> laptop's stale edit is superseded (not silently overwriting web!)
        var summary = await SyncDeviceAsync(laptop, server, token);
        Assert.Equal(1, summary.PushedSuperseded);

        var laptopAfter = (await laptop.Client.GetFromJsonAsync<ItemDetailDto>($"/api/items/{shared.Id}", JsonOpts))!;
        Assert.Equal(SidroIds.StatusDone, laptopAfter.StatusId);
        Assert.True(laptopAfter.IsClosed);

        var conflicts = (await server.Client.GetFromJsonAsync<List<ConflictDto>>("/api/sync/conflicts", JsonOpts))!;
        Assert.Contains(conflicts, c => c.RowId == shared.Id);
    }
}
