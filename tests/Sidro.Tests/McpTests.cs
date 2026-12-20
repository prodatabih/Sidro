using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sidro.Core.Entities;
using Sidro.Data;
using Sidro.Data.Models;
using Sidro.Mcp;

namespace Sidro.Tests;

public class McpTests
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private static async Task<(HttpStatusCode Status, JsonElement Payload)> CallMcpToolAsync(
        HttpClient rawClient,
        string mcpToken,
        string toolName,
        object? arguments = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", mcpToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        var rpc = new
        {
            jsonrpc = "2.0",
            id = Guid.NewGuid().ToString("N"),
            method = "tools/call",
            @params = new
            {
                name = toolName,
                arguments = arguments ?? new { }
            }
        };
        req.Content = new StringContent(JsonSerializer.Serialize(rpc), Encoding.UTF8, "application/json");

        var res = await rawClient.SendAsync(req);
        var rawBody = await res.Content.ReadAsStringAsync();

        // Streamable HTTP may reply as plain JSON or SSE (`data: {...}`)
        var jsonText = rawBody;
        if (res.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            var dataLines = rawBody
                .Split('\n')
                .Where(l => l.StartsWith("data:", StringComparison.Ordinal))
                .Select(l => l["data:".Length..].Trim())
                .Where(l => !string.IsNullOrEmpty(l))
                .ToList();
            jsonText = dataLines.LastOrDefault() ?? "{}";
        }

        var doc = string.IsNullOrWhiteSpace(jsonText)
            ? default
            : JsonSerializer.Deserialize<JsonElement>(jsonText);
        return (res.StatusCode, doc);
    }

    private static string ExtractToolText(JsonElement rpcResponse)
    {
        var result = rpcResponse.GetProperty("result");
        var content = result.GetProperty("content");
        return content[0].GetProperty("text").GetString() ?? string.Empty;
    }

    private static bool IsToolError(JsonElement rpcResponse)
    {
        if (rpcResponse.TryGetProperty("error", out _)) return true;
        if (rpcResponse.TryGetProperty("result", out var res) &&
            res.TryGetProperty("isError", out var isErr) &&
            isErr.ValueKind == JsonValueKind.True)
        {
            return true;
        }
        return false;
    }

    [Fact]
    public async Task AC13_DeniedItemsCategoriesSubtasksAndAttachmentsNeverLeakToAnyMcpTool()
    {
        AiConnectionService.ResetRateLimitsForTests();
        await using var host = await SidroTestHost.CreateAsync();

        // Create MCP token (default read/capture/propose)
        var tokenRes = await host.Client.PostAsJsonAsync("/api/ai-connections", new { name = "Test AI", allowWrite = false });
        Assert.Equal(HttpStatusCode.Created, tokenRes.StatusCode);
        var tokenBody = await tokenRes.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        var mcpToken = tokenBody.GetProperty("token").GetString()!;

        // 1. Visible item
        var visRes = await host.Client.PostAsJsonAsync("/api/items", new
        {
            title = "Vidljiva faktura Elektroprivreda",
            body = "Javni tekst vidljiv AI-ju tajnakljucna99",
            priority = 1,
            dueOn = "2026-12-20"
        });
        var visibleItem = (await visRes.Content.ReadFromJsonAsync<ItemDetailDto>(JsonOpts))!;

        // 2. Denied item via !p (ai_access = deny) + subtask + attachment with searchable text
        var deniedRes = await host.Client.PostAsJsonAsync("/api/items", new
        {
            rawLine = "Privatni nalaz doktora !p !1 @2026-12-20",
            body = "Strogo povjerljivo tajnakljucna99"
        });
        var deniedItem = (await deniedRes.Content.ReadFromJsonAsync<ItemDetailDto>(JsonOpts))!;

        // Subtask of denied item (even though subtask itself has ai_access = allow!)
        var deniedSubRes = await host.Client.PostAsJsonAsync("/api/items", new
        {
            title = "Podzadatak privatnog nalaza tajnakljucna99",
            parentId = deniedItem.Id,
            priority = 1,
            dueOn = "2026-12-20"
        });
        var deniedSub = (await deniedSubRes.Content.ReadFromJsonAsync<ItemDetailDto>(JsonOpts))!;

        // Attach searchable attachment to denied item directly in DB
        using (var scope = host.App.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SidroDbContext>();
            var repo = scope.ServiceProvider.GetRequiredService<ItemRepository>();
            var now = DateTimeOffset.UtcNow.ToString("O");
            db.Attachments.Add(new AttachmentEntity
            {
                Id = "att-denied-1",
                ItemId = deniedItem.Id,
                FileName = "tajni_nalaz.pdf",
                MimeType = "application/pdf",
                SizeBytes = 123,
                Sha256 = "abc123",
                TextState = AttachmentTextStates.Text,
                ExtractedText = "Tajni prilog tekst tajnakljucna99",
                CreatedAt = now,
                UpdatedAt = now,
                UpdatedBy = "test",
                IsDeleted = false,
                Dirty = true
            });
            await db.SaveChangesAsync();
            await repo.UpsertFtsRowAsync(deniedItem.Id, CancellationToken.None);
        }

        // 3. Item in category with allow_ai = 0 ("Finansije" seeded with allow_ai = 0)
        var cats = (await host.Client.GetFromJsonAsync<List<CategoryDto>>("/api/categories", JsonOpts))!;
        var financeCat = cats.Single(c => c.Name == "Finansije");
        Assert.False(financeCat.AllowAi);

        var catDeniedRes = await host.Client.PostAsJsonAsync("/api/items", new
        {
            title = "Stanje računa tajnakljucna99",
            categoryIds = new[] { financeCat.Id },
            priority = 1,
            dueOn = "2026-12-20"
        });
        var catDeniedItem = (await catDeniedRes.Content.ReadFromJsonAsync<ItemDetailDto>(JsonOpts))!;

        // --- Verify ALL read MCP tools strictly hide denied items, category-denied items, subtasks, and attachments ---

        // list_inbox
        var (sInbox, rInbox) = await CallMcpToolAsync(host.UnauthenticatedClient, mcpToken, "list_inbox");
        Assert.Equal(HttpStatusCode.OK, sInbox);
        var inboxText = ExtractToolText(rInbox);
        Assert.Contains(visibleItem.Id, inboxText);
        Assert.DoesNotContain(deniedItem.Id, inboxText);
        Assert.DoesNotContain(deniedSub.Id, inboxText);
        Assert.DoesNotContain(catDeniedItem.Id, inboxText);

        // search_items (keyword present in ALL 4 items + denied attachment)
        var (sSearch, rSearch) = await CallMcpToolAsync(host.UnauthenticatedClient, mcpToken, "search_items",
            new { query = "tajnakljucna99" });
        Assert.Equal(HttpStatusCode.OK, sSearch);
        var searchText = ExtractToolText(rSearch);
        Assert.Contains(visibleItem.Id, searchText);
        Assert.DoesNotContain(deniedItem.Id, searchText);
        Assert.DoesNotContain(deniedSub.Id, searchText);
        Assert.DoesNotContain(catDeniedItem.Id, searchText);
        Assert.DoesNotContain("tajni_nalaz.pdf", searchText);

        // daily_plan
        var (sPlan, rPlan) = await CallMcpToolAsync(host.UnauthenticatedClient, mcpToken, "daily_plan",
            new { date = "2026-12-20" });
        Assert.Equal(HttpStatusCode.OK, sPlan);
        var planText = ExtractToolText(rPlan);
        Assert.Contains(visibleItem.Id, planText);
        Assert.DoesNotContain(deniedItem.Id, planText);
        Assert.DoesNotContain(deniedSub.Id, planText);
        Assert.DoesNotContain(catDeniedItem.Id, planText);

        // get_item on denied item, denied subtask, and category-denied item must ALL fail
        foreach (var forbiddenId in new[] { deniedItem.Id, deniedSub.Id, catDeniedItem.Id })
        {
            var (_, rGet) = await CallMcpToolAsync(host.UnauthenticatedClient, mcpToken, "get_item",
                new { item_id = forbiddenId });
            Assert.True(IsToolError(rGet), $"get_item trebao odbiti zabranjenu stavku {forbiddenId}");
        }

        // get_item on visible item succeeds and wraps external text in untrusted_content
        var (sVisGet, rVisGet) = await CallMcpToolAsync(host.UnauthenticatedClient, mcpToken, "get_item",
            new { item_id = visibleItem.Id });
        Assert.Equal(HttpStatusCode.OK, sVisGet);
        Assert.False(IsToolError(rVisGet));
        var visGetText = ExtractToolText(rVisGet);
        Assert.Contains("untrusted_content", visGetText);
    }

    [Fact]
    public async Task AC14_ProposeTriageDoesNotModifyItem_AndSelectiveConfirmCreatesOnlyChosenSubtasks()
    {
        AiConnectionService.ResetRateLimitsForTests();
        await using var host = await SidroTestHost.CreateAsync();

        var tokenRes = await host.Client.PostAsJsonAsync("/api/ai-connections", new { name = "Trijaža AI", allowWrite = false });
        var mcpToken = (await tokenRes.Content.ReadFromJsonAsync<JsonElement>(JsonOpts)).GetProperty("token").GetString()!;

        var itemRes = await host.Client.PostAsJsonAsync("/api/items", new
        {
            title = "Ugovor za internet",
            body = "Potrebno potpisati aneks i platiti priključak do 25.12."
        });
        var item = (await itemRes.Content.ReadFromJsonAsync<ItemDetailDto>(JsonOpts))!;

        // 1. MCP propose_triage submits summary, category, priority, due_on, and 3 subtasks
        var (sProp, rProp) = await CallMcpToolAsync(host.UnauthenticatedClient, mcpToken, "propose_triage", new
        {
            item_id = item.Id,
            summary = "Potpisati aneks i platiti priključak",
            category_names = new[] { "Računi", "Posao" },
            priority = 1,
            due_on = "2026-12-25",
            subtasks = new[]
            {
                new { title = "Provjeriti stavke ugovora", due_on = "2026-12-22" },
                new { title = "Potpisati aneks", due_on = "2026-12-24" },
                new { title = "Nepotrebni podzadatak", due_on = "2026-12-26" }
            }
        });
        Assert.Equal(HttpStatusCode.OK, sProp);
        Assert.False(IsToolError(rProp));

        // 2. Item itself MUST remain unmodified before user decision!
        var beforeDecision = (await host.Client.GetFromJsonAsync<ItemDetailDto>($"/api/items/{item.Id}", JsonOpts))!;
        Assert.Null(beforeDecision.AiSummary);
        Assert.Equal(2, beforeDecision.Priority);
        Assert.Null(beforeDecision.DueOn);
        Assert.Empty(beforeDecision.Categories);
        Assert.Empty(beforeDecision.Subtasks);
        Assert.NotNull(beforeDecision.PendingProposal);

        var proposalId = beforeDecision.PendingProposal!.Id;

        // 3. User selectively confirms ONLY summary, "Računi" category, and subtask indexes [0, 1] (NOT index 2, NOT due_on)
        var decideRes = await host.Client.PostAsJsonAsync($"/api/proposals/{proposalId}/decide", new
        {
            rejectAll = false,
            applySummary = true,
            applyPriority = true,
            applyDueOn = false,
            confirmedCategoryNames = new[] { "Računi" },
            confirmedSubtaskIndexes = new[] { 0, 1 }
        });
        Assert.Equal(HttpStatusCode.OK, decideRes.StatusCode);

        var decidedBody = await decideRes.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        Assert.Equal("partial", decidedBody.GetProperty("proposal").GetProperty("state").GetString());
        Assert.Equal(2, decidedBody.GetProperty("subtasksCreated").GetInt32());

        var afterDecision = (await host.Client.GetFromJsonAsync<ItemDetailDto>($"/api/items/{item.Id}", JsonOpts))!;
        Assert.Equal("Potpisati aneks i platiti priključak", afterDecision.AiSummary);
        Assert.Equal(1, afterDecision.Priority);
        Assert.Null(afterDecision.DueOn); // not confirmed!
        Assert.Single(afterDecision.Categories);
        Assert.Equal("Računi", afterDecision.Categories[0].Name);
        Assert.Equal(2, afterDecision.Subtasks.Count);
        Assert.Contains(afterDecision.Subtasks, s => s.Title == "Provjeriti stavke ugovora");
        Assert.Contains(afterDecision.Subtasks, s => s.Title == "Potpisati aneks");
        Assert.DoesNotContain(afterDecision.Subtasks, s => s.Title == "Nepotrebni podzadatak");
        Assert.Null(afterDecision.PendingProposal);
    }

    [Fact]
    public async Task AC15_TokenWithoutWriteRejected_EnablingWriteAllowsOrganizeAndComplete_AndAuditHasNoContent()
    {
        AiConnectionService.ResetRateLimitsForTests();
        await using var host = await SidroTestHost.CreateAsync();

        var tokenRes = await host.Client.PostAsJsonAsync("/api/ai-connections", new { name = "ReadOnly AI", allowWrite = false });
        var tokenPayload = await tokenRes.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        var connId = tokenPayload.GetProperty("connection").GetProperty("id").GetString()!;
        var mcpToken = tokenPayload.GetProperty("token").GetString()!;

        var itemRes = await host.Client.PostAsJsonAsync("/api/items", new { title = "TajniNaslovKojeNeIdeUAudit", body = "TajnoTijelo123" });
        var item = (await itemRes.Content.ReadFromJsonAsync<ItemDetailDto>(JsonOpts))!;

        // Without write scope: organize_item and complete_task MUST fail
        var (_, rOrgDenied) = await CallMcpToolAsync(host.UnauthenticatedClient, mcpToken, "organize_item",
            new { item_id = item.Id, priority = 1 });
        Assert.True(IsToolError(rOrgDenied));
        Assert.Contains("write", ExtractToolText(rOrgDenied), StringComparison.OrdinalIgnoreCase);

        var (_, rCompDenied) = await CallMcpToolAsync(host.UnauthenticatedClient, mcpToken, "complete_task",
            new { item_id = item.Id });
        Assert.True(IsToolError(rCompDenied));
        Assert.Contains("write", ExtractToolText(rCompDenied), StringComparison.OrdinalIgnoreCase);

        // Enable write scope via REST API
        var patchRes = await host.Client.PatchAsJsonAsync($"/api/ai-connections/{connId}", new { allowWrite = true });
        Assert.Equal(HttpStatusCode.OK, patchRes.StatusCode);

        // Unknown category returns error listing valid categories
        var (_, rBadCat) = await CallMcpToolAsync(host.UnauthenticatedClient, mcpToken, "organize_item",
            new { item_id = item.Id, category_names = new[] { "NepostojecaKategorija" } });
        Assert.True(IsToolError(rBadCat));
        Assert.Contains("Računi", ExtractToolText(rBadCat));

        // Now organize_item and complete_task succeed
        var (_, rOrgOk) = await CallMcpToolAsync(host.UnauthenticatedClient, mcpToken, "organize_item",
            new { item_id = item.Id, priority = 1, category_names = new[] { "Posao" } });
        Assert.False(IsToolError(rOrgOk));

        var (_, rCompOk) = await CallMcpToolAsync(host.UnauthenticatedClient, mcpToken, "complete_task",
            new { item_id = item.Id });
        Assert.False(IsToolError(rCompOk));

        var updated = (await host.Client.GetFromJsonAsync<ItemDetailDto>($"/api/items/{item.Id}", JsonOpts))!;
        Assert.True(updated.IsClosed);
        Assert.Equal(1, updated.Priority);

        // Verify audit_log logged MCP calls with ZERO item content
        var auditRows = (await host.Client.GetFromJsonAsync<List<AuditLogEntity>>("/api/audit-log?limit=50", JsonOpts))!;
        Assert.Contains(auditRows, a => a.EventType == "mcp_tool" && a.Detail == "organize_item" && a.TargetId == item.Id);
        Assert.Contains(auditRows, a => a.EventType == "mcp_tool" && a.Detail == "complete_task" && a.TargetId == item.Id);
        var auditSerialized = JsonSerializer.Serialize(auditRows);
        Assert.DoesNotContain("TajniNaslovKojeNeIdeUAudit", auditSerialized);
        Assert.DoesNotContain("TajnoTijelo123", auditSerialized);
        Assert.DoesNotContain(mcpToken, auditSerialized);

        // Revoking token immediately blocks /mcp with 401
        var delRes = await host.Client.DeleteAsync($"/api/ai-connections/{connId}");
        Assert.Equal(HttpStatusCode.NoContent, delRes.StatusCode);
        var (statusAfterRevoke, _) = await CallMcpToolAsync(host.UnauthenticatedClient, mcpToken, "list_reference");
        Assert.Equal(HttpStatusCode.Unauthorized, statusAfterRevoke);
    }

    [Fact]
    public void AC17_SidroMcpDoesNotReferenceSidroVault()
    {
        // 1. Assembly metadata check
        var mcpAssembly = typeof(SidroMcpTools).Assembly;
        var referencedNames = mcpAssembly.GetReferencedAssemblies().Select(a => a.Name).ToList();
        Assert.DoesNotContain("Sidro.Vault", referencedNames, StringComparer.OrdinalIgnoreCase);

        // 2. Project file (.csproj) check
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? csprojPath = null;
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Sidro.Mcp", "Sidro.Mcp.csproj");
            if (File.Exists(candidate))
            {
                csprojPath = candidate;
                break;
            }
            dir = dir.Parent;
        }

        Assert.NotNull(csprojPath);
        var doc = XDocument.Load(csprojPath!);
        var projectRefs = doc.Descendants("ProjectReference")
            .Select(e => e.Attribute("Include")?.Value ?? string.Empty)
            .ToList();
        Assert.DoesNotContain(projectRefs, r => r.Contains("Sidro.Vault", StringComparison.OrdinalIgnoreCase));
    }
}
