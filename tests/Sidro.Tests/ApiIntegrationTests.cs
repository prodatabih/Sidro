using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sidro.Api;
using Sidro.Api.Security;
using Sidro.Api.Services;
using Sidro.Core;
using Sidro.Core.Entities;
using Sidro.Data;
using Sidro.Data.Models;
using Sidro.Mcp;

namespace Sidro.Tests;

public sealed class SidroTestHost : IAsyncDisposable
{
    public string TempDir { get; }
    public WebApplication App { get; }
    public HttpClient Client { get; }
    public HttpClient UnauthenticatedClient { get; }
    public string ApiKey { get; }

    private SidroTestHost(string tempDir, WebApplication app, string apiKey)
    {
        TempDir = tempDir;
        App = app;
        ApiKey = apiKey;

        var server = app.GetTestServer();
        Client = server.CreateClient();
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        Client.DefaultRequestHeaders.Add("X-Sidro-Client", "test");

        UnauthenticatedClient = server.CreateClient();
    }

    public static async Task<SidroTestHost> CreateAsync(IOcrEngine? customOcr = null, IHotkeyRebindHandler? hotkeyHandler = null)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "sidro_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        var apiKey = "sidro_local_test_" + Guid.NewGuid().ToString("N");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        var dataOptions = new SidroDataOptions { DataDirectory = tempDir };
        var authOptions = new SidroAuthOptions
        {
            FixedLocalApiKey = apiKey,
            RequireHostValidation = true
        };

        builder.Services.AddSidroData(dataOptions);
        builder.Services.AddSingleton(new Sidro.Vault.VaultOptions
        {
            VaultDbPath = Path.Combine(tempDir, "sidro-vault.db"),
            DeviceId = "test"
        });
        builder.Services.AddSingleton<Sidro.Vault.VaultStore>();
        builder.Services.AddSidroMcp();
        builder.Services.AddSingleton(authOptions);
        builder.Services.AddSingleton(new SidroAuthService(authOptions, tempDir));
        builder.Services.AddScoped<ServerAccountService>();
        builder.Services.AddScoped<SyncServerService>();
        builder.Services.AddScoped<SyncClientService>();
        builder.Services.AddScoped<BackupService>();
        builder.Services.AddSingleton<OcrSignal>();
        builder.Services.AddSingleton<IOcrEngine>(customOcr ?? new FakeOcrEngine());
        builder.Services.AddSingleton<IHotkeyRebindHandler>(hotkeyHandler ?? new NoOpHotkeyRebindHandler());
        builder.Services.AddScoped<IngestService>();
        builder.Services.AddSingleton<OcrBackgroundService>();

        var app = builder.Build();
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SidroDbContext>();
            await SidroDatabaseInitializer.InitializeAsync(db, dataOptions);
            await app.Services.GetRequiredService<Sidro.Vault.VaultStore>().EnsureInitializedAsync();
        }

        app.UseMiddleware<SidroSecurityMiddleware>();
        Sidro.Api.Endpoints.ApiEndpoints.MapSidroApi(app);
        app.MapMcp("/mcp");

        await app.StartAsync();
        return new SidroTestHost(tempDir, app, apiKey);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        UnauthenticatedClient.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
        try { Directory.Delete(TempDir, recursive: true); } catch { /* ignore */ }
    }

    private sealed class FakeOcrEngine : IOcrEngine
    {
        public Task<string> RecognizeImageAsync(byte[] pngBytes, string languages, CancellationToken ct = default) =>
            Task.FromResult("Skenirani račun Elektroprivreda broj 998877 Đorđević");
    }
}

public class ApiIntegrationTests
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    [Fact]
    public async Task AC01_QuickCaptureCompletesUnder300Ms()
    {
        await using var host = await SidroTestHost.CreateAsync();

        // Warm up once
        var warm = await host.Client.PostAsJsonAsync("/api/items", new { rawLine = "Zagrijavanje" });
        Assert.Equal(HttpStatusCode.Created, warm.StatusCode);

        var sw = Stopwatch.StartNew();
        var res = await host.Client.PostAsJsonAsync("/api/items", new { rawLine = "Plati porez #računi @sutra !1" });
        sw.Stop();

        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        Assert.True(sw.ElapsedMilliseconds < 300, $"Brzi unos trajao {sw.ElapsedMilliseconds} ms (limit 300 ms).");

        var item = await res.Content.ReadFromJsonAsync<ItemDetailDto>(JsonOpts);
        Assert.NotNull(item);
        Assert.Equal("Plati porez", item.Title);
        Assert.Equal(1, item.Priority);
        Assert.Contains(item.Categories, c => c.Name == "Računi");
    }

    [Fact]
    public async Task AC03_EmailIdentityDeduplicatesAndRestoresDeleted()
    {
        await using var host = await SidroTestHost.CreateAsync();

        var eml = """
            From: Elektroprivreda <racuni@epbih.ba>
            To: korisnik@example.com
            Subject: Račun za električnu energiju
            Date: Thu, 17 Dec 2026 10:15:00 +0100
            Message-ID: <EPBIH-2026-12-001@epbih.ba>
            MIME-Version: 1.0
            Content-Type: text/plain; charset=utf-8

            Poštovani, vaš račun za decembar iznosi 84,50 KM.
            """;

        var emlBytes = Encoding.UTF8.GetBytes(eml);

        // First ingest -> 201 Created
        var res1 = await PostFileAsync(host.Client, emlBytes, "racun.eml");
        Assert.Equal(HttpStatusCode.Created, res1.StatusCode);
        var body1 = await res1.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        var id1 = body1.GetProperty("item").GetProperty("id").GetString()!;
        Assert.False(body1.GetProperty("duplicate").GetBoolean());

        // Second ingest (same Message-ID) -> 200 OK with duplicate: true and identical ID
        var res2 = await PostFileAsync(host.Client, emlBytes, "kopija.eml");
        Assert.Equal(HttpStatusCode.OK, res2.StatusCode);
        var body2 = await res2.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        Assert.Equal(id1, body2.GetProperty("item").GetProperty("id").GetString());
        Assert.True(body2.GetProperty("duplicate").GetBoolean());

        // Fallback email-json ingest with same Message-ID also deduplicates to the exact same ID
        var res3 = await host.Client.PostAsJsonAsync("/api/ingest/email-json", new
        {
            title = "Račun za električnu energiju",
            body = "Fallback",
            senderEmail = "racuni@epbih.ba",
            messageId = "epbih-2026-12-001@epbih.ba",
            sourceApp = "ext",
            @private = false
        });
        Assert.Equal(HttpStatusCode.OK, res3.StatusCode);
        var body3 = await res3.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        Assert.Equal(id1, body3.GetProperty("item").GetProperty("id").GetString());
        Assert.True(body3.GetProperty("duplicate").GetBoolean());

        // Soft-delete item, then re-drop -> restores same ID
        var del = await host.Client.DeleteAsync($"/api/items/{id1}");
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);

        var res4 = await PostFileAsync(host.Client, emlBytes, "ponovo.eml");
        Assert.Equal(HttpStatusCode.Created, res4.StatusCode);
        var body4 = await res4.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        Assert.Equal(id1, body4.GetProperty("item").GetProperty("id").GetString());
        Assert.True(body4.GetProperty("restored").GetBoolean());
    }

    [Fact]
    public async Task AC04_ScannedPdfWithoutTextLayerIsSearchableAfterOcr()
    {
        await using var host = await SidroTestHost.CreateAsync();

        // Valid minimal single-page PDF with NO text layer (simulating a scanned PDF)
        var scannedPdfBytes = BuildBlankValidPdf();

        var res = await PostFileAsync(host.Client, scannedPdfBytes, "sken_racun.pdf");
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);

        // Run OCR worker directly for deterministic test execution
        var ocrWorker = host.App.Services.GetRequiredService<OcrBackgroundService>();
        await ocrWorker.ProcessAllPendingAsync();

        // Search by word recognized only via OCR (including Đ -> d folding!)
        var search = await host.Client.GetFromJsonAsync<PagedResult<ItemListEntryDto>>("/api/items?q=998877", JsonOpts);
        Assert.NotNull(search);
        Assert.Single(search.Items);
        Assert.Equal("sken_racun", search.Items[0].Title);

        var searchDj = await host.Client.GetFromJsonAsync<PagedResult<ItemListEntryDto>>("/api/items?q=dordevic", JsonOpts);
        Assert.NotNull(searchDj);
        Assert.Single(searchDj.Items);

        // Verify attachment state is "ocr"
        var detail = await host.Client.GetFromJsonAsync<ItemDetailDto>($"/api/items/{search.Items[0].Id}", JsonOpts);
        Assert.NotNull(detail);
        Assert.Single(detail.Attachments);
        Assert.Equal(AttachmentTextStates.Ocr, detail.Attachments[0].TextState);
    }

    [Fact]
    public async Task AC05_SearchHandlesDiacriticsDjPrefixAndExactPhrase()
    {
        await using var host = await SidroTestHost.CreateAsync();

        await host.Client.PostAsJsonAsync("/api/items", new { title = "Plaćanje Računa za februar", body = "Kontakt: Marko Đorđević" });
        await host.Client.PostAsJsonAsync("/api/items", new { title = "Ugovor za internet", body = "Ovo je tačna fraza za testiranje." });
        await host.Client.PostAsJsonAsync("/api/items", new { title = "Druga bilješka", body = "Ovdje su tačna i negdje daleko fraza razdvojene." });

        // racun -> Računa
        var r1 = await host.Client.GetFromJsonAsync<PagedResult<ItemListEntryDto>>("/api/items?q=racun", JsonOpts);
        Assert.NotNull(r1);
        Assert.Single(r1.Items);
        Assert.Contains("Računa", r1.Items[0].Title);

        // dordevic -> Đorđević
        var r2 = await host.Client.GetFromJsonAsync<PagedResult<ItemListEntryDto>>("/api/items?q=dordevic", JsonOpts);
        Assert.NotNull(r2);
        Assert.Single(r2.Items);
        Assert.Contains("Računa", r2.Items[0].Title);

        // Exact phrase in quotes matches ONLY adjacent words
        var phrase = Uri.EscapeDataString("\"tačna fraza\"");
        var r3 = await host.Client.GetFromJsonAsync<PagedResult<ItemListEntryDto>>($"/api/items?q={phrase}", JsonOpts);
        Assert.NotNull(r3);
        Assert.Single(r3.Items);
        Assert.Equal("Ugovor za internet", r3.Items[0].Title);
    }

    [Fact]
    public async Task AC16_EveryRegisteredApiRouteReturns401WithoutAuth()
    {
        await using var host = await SidroTestHost.CreateAsync();

        var endpointDataSource = host.App.Services.GetRequiredService<EndpointDataSource>();
        var routeEndpoints = endpointDataSource.Endpoints.OfType<RouteEndpoint>().ToList();
        Assert.NotEmpty(routeEndpoints);

        var testedCount = 0;
        foreach (var ep in routeEndpoints)
        {
            var pattern = ep.RoutePattern.RawText;
            if (string.IsNullOrEmpty(pattern) || !pattern.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                continue;

            var httpMethods = ep.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"];
            var concretePath = pattern.Replace("{id}", "00000000-0000-0000-0000-000000000000");

            foreach (var method in httpMethods)
            {
                using var req = new HttpRequestMessage(new HttpMethod(method), concretePath);
                req.Headers.Add("X-Sidro-Client", "probe");
                if (method is "POST" or "PUT" or "PATCH")
                {
                    req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                }

                var resp = await host.UnauthenticatedClient.SendAsync(req);
                Assert.True(
                    resp.StatusCode == HttpStatusCode.Unauthorized,
                    $"Ruta {method} {pattern} vratila {resp.StatusCode} umjesto 401 bez autentifikacije!");
                testedCount++;
            }
        }

        Assert.True(testedCount >= 20, $"Očekivano bar 20 registrovanih API ruta, testirano {testedCount}.");
    }

    [Fact]
    public async Task Auth_OneTimeCodeExchangesForHttpOnlyCookieAndRejectsReuse()
    {
        await using var host = await SidroTestHost.CreateAsync();
        var auth = host.App.Services.GetRequiredService<SidroAuthService>();
        var code = auth.IssueOneTimeCode();

        // First exchange succeeds and sets HttpOnly; SameSite=Strict cookie
        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/auth/exchange");
        req1.Headers.Add("X-Sidro-Client", "web");
        req1.Content = JsonContent.Create(new { code });
        var resp1 = await host.UnauthenticatedClient.SendAsync(req1);

        Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
        Assert.True(resp1.Headers.TryGetValues("Set-Cookie", out var cookies));
        var setCookie = cookies.First();
        Assert.Contains("sidro_session=", setCookie);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);

        // Second exchange of same one-time code fails with 401
        using var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/auth/exchange");
        req2.Headers.Add("X-Sidro-Client", "web");
        req2.Content = JsonContent.Create(new { code });
        var resp2 = await host.UnauthenticatedClient.SendAsync(req2);
        Assert.Equal(HttpStatusCode.Unauthorized, resp2.StatusCode);

        // Using the cookie authenticates API requests
        var cookiePair = setCookie.Split(';')[0];
        using var meReq = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        meReq.Headers.Add("Cookie", cookiePair);
        var meResp = await host.UnauthenticatedClient.SendAsync(meReq);
        Assert.Equal(HttpStatusCode.OK, meResp.StatusCode);
    }

    [Fact]
    public async Task Attachments_ServeSecurityHeadersAndUnsupportedFilesRecordFailedIngest()
    {
        await using var host = await SidroTestHost.CreateAsync();

        // Unsupported binary -> 415 and visible in failed-ingests
        var badRes = await PostFileAsync(host.Client, [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00], "virus.pdf");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, badRes.StatusCode);

        var failed = await host.Client.GetFromJsonAsync<JsonElement>("/api/failed-ingests", JsonOpts);
        Assert.Equal(1, failed.GetProperty("failedIngests").GetArrayLength());

        // Valid PDF -> attachment served with nosniff & sandbox CSP
        var pdfRes = await PostFileAsync(host.Client, BuildBlankValidPdf(), "ugovor.pdf");
        Assert.Equal(HttpStatusCode.Created, pdfRes.StatusCode);
        var pdfJson = await pdfRes.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        var attId = pdfJson.GetProperty("item").GetProperty("attachments")[0].GetProperty("id").GetString()!;

        var contentRes = await host.Client.GetAsync($"/api/attachments/{attId}/content");
        Assert.Equal(HttpStatusCode.OK, contentRes.StatusCode);
        Assert.Equal("nosniff", contentRes.Headers.GetValues("X-Content-Type-Options").First());
        Assert.Equal("sandbox", contentRes.Headers.GetValues("Content-Security-Policy").First());
    }

    [Fact]
    public async Task AC08_CategoryRemovalUsesSoftDeleteForSyncReadiness()
    {
        await using var host = await SidroTestHost.CreateAsync();

        var created = await host.Client.PostAsJsonAsync("/api/items", new { rawLine = "Test stavka #posao #računi" });
        var item = await created.Content.ReadFromJsonAsync<ItemDetailDto>(JsonOpts);
        Assert.NotNull(item);
        Assert.Equal(2, item.Categories.Count);

        // Remove Posao, keep only Računi
        var patch = await host.Client.PatchAsJsonAsync($"/api/items/{item.Id}", new
        {
            categoryIds = new[] { SidroIds.CategoryBills }
        });
        Assert.Equal(HttpStatusCode.OK, patch.StatusCode);

        using var scope = host.App.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SidroDbContext>();
        var removedLink = await db.ItemCategories
            .FirstOrDefaultAsync(ic => ic.ItemId == item.Id && ic.CategoryId == SidroIds.CategoryWork);
        Assert.NotNull(removedLink);
        Assert.True(removedLink.IsDeleted);
        Assert.True(removedLink.Dirty);
    }

    [Fact]
    public async Task Settings_LiveHotkeyRebindSucceedsAndRejectsConflict()
    {
        var fakeHandler = new FakeHotkeyHandler();
        await using var host = await SidroTestHost.CreateAsync(hotkeyHandler: fakeHandler);

        // Valid hotkey rebinds live and persists normalized value
        var okResp = await host.Client.PutAsJsonAsync("/api/settings", new Dictionary<string, string>
        {
            ["hotkey"] = "Ctrl+ALT+S"
        });
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
        var okSettings = await okResp.Content.ReadFromJsonAsync<Dictionary<string, string>>(JsonOpts);
        Assert.Equal("Ctrl+Alt+S", okSettings?["hotkey"]);
        Assert.Equal("Ctrl+Alt+S", fakeHandler.LastApplied);

        // Taken/conflicting hotkey returns 409 and does NOT overwrite saved hotkey
        var conflictResp = await host.Client.PutAsJsonAsync("/api/settings", new Dictionary<string, string>
        {
            ["hotkey"] = "Ctrl+Alt+Z"
        });
        Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);

        var saved = await host.Client.GetFromJsonAsync<Dictionary<string, string>>("/api/settings", JsonOpts);
        Assert.Equal("Ctrl+Alt+S", saved?["hotkey"]);
    }

    [Fact]
    public async Task Ingest_EmailBundleSavesAttachmentsAndUpgradesExistingItem()
    {
        await using var host = await SidroTestHost.CreateAsync();

        // First import without attachment (simulating earlier Gmail JSON capture)
        var initial = await host.Client.PostAsJsonAsync("/api/ingest/email-json", new
        {
            title = "Faktura Telekom",
            body = "U prilogu faktura.",
            senderName = "BH Telecom",
            senderEmail = "racuni@bhtelecom.ba",
            messageId = "gmail:19abc123",
            sourceApp = "gmail",
            @private = false
        });
        Assert.Equal(HttpStatusCode.Created, initial.StatusCode);
        var initialJson = await initial.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        var itemId = initialJson.GetProperty("item").GetProperty("id").GetString()!;
        Assert.Equal(0, initialJson.GetProperty("item").GetProperty("attachments").GetArrayLength());

        // Re-import via /api/ingest/email-bundle with PDF attachment -> attaches PDF to the SAME item and triggers OCR
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(JsonSerializer.Serialize(new
        {
            title = "Faktura Telekom",
            body = "U prilogu faktura.",
            senderName = "BH Telecom",
            senderEmail = "racuni@bhtelecom.ba",
            messageId = "gmail:19abc123",
            sourceApp = "gmail",
            @private = false
        })), "metadata");
        var pdfBytes = BuildBlankValidPdf();
        var pdfContent = new ByteArrayContent(pdfBytes);
        pdfContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(pdfContent, "attachments", "faktura_decembar.pdf");

        var bundleResp = await host.Client.PostAsync("/api/ingest/email-bundle", form);
        Assert.Equal(HttpStatusCode.OK, bundleResp.StatusCode);
        var bundleJson = await bundleResp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        Assert.Equal(itemId, bundleJson.GetProperty("item").GetProperty("id").GetString());
        Assert.Equal(1, bundleJson.GetProperty("attachmentsAdded").GetInt32());
        Assert.Equal(1, bundleJson.GetProperty("item").GetProperty("attachments").GetArrayLength());

        // Run OCR and verify attachment text is searchable
        var ocrWorker = host.App.Services.GetRequiredService<OcrBackgroundService>();
        await ocrWorker.ProcessAllPendingAsync();

        var found = await host.Client.GetFromJsonAsync<PagedResult<ItemListEntryDto>>("/api/items?q=998877", JsonOpts);
        Assert.NotNull(found);
        Assert.Single(found.Items);
        Assert.Equal(itemId, found.Items[0].Id);
    }

    private sealed class FakeHotkeyHandler : IHotkeyRebindHandler
    {
        public string LastApplied { get; private set; } = "Ctrl+Alt+Space";

        public HotkeyApplyResult TryApplyHotkey(string requestedHotkey)
        {
            if (requestedHotkey.Equals("Ctrl+Alt+Z", StringComparison.OrdinalIgnoreCase))
            {
                return new HotkeyApplyResult(true, false, LastApplied, "Prečica je zauzeta.");
            }
            LastApplied = "Ctrl+Alt+S";
            return new HotkeyApplyResult(true, true, LastApplied, null);
        }
    }

    private static async Task<HttpResponseMessage> PostFileAsync(HttpClient client, byte[] bytes, string fileName, bool isPrivate = false)
    {
        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(bytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(fileContent, "file", fileName);
        form.Add(new StringContent(isPrivate ? "true" : "false"), "private");
        form.Add(new StringContent("test"), "sourceApp");
        return await client.PostAsync("/api/ingest/file", form);
    }

    /// <summary>
    /// Builds a valid, spec-compliant 1-page PDF 1.4 with an empty content stream (0 text chars),
    /// triggering the scanned-PDF OCR path in PdfPig + PDFtoImage.
    /// </summary>
    private static byte[] BuildBlankValidPdf()
    {
        var sb = new StringBuilder();
        var offsets = new List<int>();
        sb.Append("%PDF-1.4\n");

        void AddObj(int num, string body)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
            sb.Append($"{num} 0 obj\n{body}\nendobj\n");
        }

        AddObj(1, "<< /Type /Catalog /Pages 2 0 R >>");
        AddObj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        AddObj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R >>");
        AddObj(4, "<< /Length 0 >>\nstream\n\nendstream");

        var xrefPos = Encoding.ASCII.GetByteCount(sb.ToString());
        sb.Append($"xref\n0 {offsets.Count + 1}\n");
        sb.Append("0000000000 65535 f \n");
        foreach (var off in offsets)
        {
            sb.Append($"{off:D10} 00000 n \n");
        }
        sb.Append($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}
