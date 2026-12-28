using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Sidro.Api.Security;
using Sidro.Api.Services;
using Sidro.Core;
using Sidro.Core.Entities;
using Sidro.Data;
using Sidro.Data.Models;

namespace Sidro.Api.Endpoints;

public static class ApiEndpoints
{
    private static readonly HashSet<string> InlineSafeMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/pdf",
        "image/png",
        "image/jpeg",
        "image/gif",
        "image/webp"
    };

    public static void MapSidroApi(this WebApplication app, string mode = "Standalone")
    {
        var api = app.MapGroup("/api");

        // --- Auth ---
        api.MapPost("/auth/exchange", (ExchangeCodeRequest? req, SidroAuthService auth, HttpContext ctx) =>
        {
            var token = auth.ExchangeOneTimeCode(req?.Code);
            if (token == null)
            {
                return Results.Json(new { code = "invalid_code", message = "Neispravan ili istekao kod za prijavu." },
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            ctx.Response.Cookies.Append(SidroAuthService.SessionCookieName, token, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Secure = ctx.Request.IsHttps,
                Path = "/",
                MaxAge = TimeSpan.FromDays(7)
            });

            return Results.Ok(new { authenticated = true, actor = "web" });
        });

        api.MapPost("/auth/login", async (LoginRequest? req, ServerAccountService accounts, ReferenceRepository refs, HttpContext ctx, CancellationToken ct) =>
        {
            var clientKey = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var res = await accounts.LoginAsync(clientKey, req?.Password, req?.TotpCode, ct);

            if (res.RateLimited)
            {
                return Results.Json(new { code = res.ErrorCode ?? "rate_limited", message = res.ErrorMessage },
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            if (!res.Success || string.IsNullOrEmpty(res.SessionToken))
            {
                return Results.Json(new { code = res.ErrorCode ?? "unauthorized", message = res.ErrorMessage ?? "Neuspješna prijava." },
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            ctx.Response.Cookies.Append(SidroAuthService.SessionCookieName, res.SessionToken, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Secure = ctx.Request.IsHttps,
                Path = "/",
                MaxAge = TimeSpan.FromDays(14)
            });

            await refs.WriteAuditAsync("account_login", "account", null, null, ct);
            return Results.Ok(new { authenticated = true, actor = "account", mode });
        });

        api.MapPost("/auth/account-password", async (ConfigureAccountRequest req, ServerAccountService accounts, ReferenceRepository refs, CancellationToken ct) =>
        {
            try
            {
                await accounts.ConfigureAccountPasswordAsync(req.Password ?? "", req.TotpSecret, ct);
                await refs.WriteAuditAsync("account_password_updated", "local", null, null, ct);
                return Results.Ok(new { configured = true });
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { code = "validation_error", message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        api.MapPost("/auth/logout", (SidroAuthService auth, HttpContext ctx) =>
        {
            if (ctx.Request.Cookies.TryGetValue(SidroAuthService.SessionCookieName, out var token))
            {
                auth.RevokeSession(token);
            }
            ctx.Response.Cookies.Delete(SidroAuthService.SessionCookieName, new CookieOptions { Path = "/" });
            return Results.Ok(new { loggedOut = true });
        });

        api.MapGet("/auth/me", (HttpContext ctx) =>
        {
            var actor = ctx.Items[SidroSecurityMiddleware.ActorItemKey]?.ToString() ?? "unknown";
            return Results.Ok(new { authenticated = true, actor, mode, version = "3.0.0" });
        });

        api.MapPost("/auth/extension-key", async (SidroAuthService auth, ReferenceRepository refs, CancellationToken ct) =>
        {
            var (plainKey, hashHex) = auth.GenerateExtensionKey();
            await refs.SetSettingAsync("ext_token_hash", hashHex, ct);
            await refs.WriteAuditAsync("ext_key_rotated", "local", null, null, ct);
            return Results.Ok(new { key = plainKey });
        });

        // --- System status ---
        api.MapGet("/status", async (SidroDbContext db, ReferenceRepository refs, CancellationToken ct) =>
        {
            var openCount = await (
                from i in db.Items.AsNoTracking()
                join s in db.Statuses.AsNoTracking() on i.StatusId equals s.Id
                where !i.IsDeleted && i.ParentId == null && !s.IsClosed
                select i.Id
            ).CountAsync(ct);

            var pendingOcr = await db.OcrQueue.AsNoTracking()
                .CountAsync(q => q.State == "pending" || q.State == "processing", ct);

            var failedOcr = await db.Attachments.AsNoTracking()
                .CountAsync(a => !a.IsDeleted && a.TextState == AttachmentTextStates.Failed, ct);

            var failedIngests = await db.FailedIngests.AsNoTracking()
                .CountAsync(f => !f.Resolved, ct);

            var pendingProposals = await (
                from p in db.AiProposals.AsNoTracking()
                join i in db.Items.AsNoTracking() on p.ItemId equals i.Id
                where !p.IsDeleted && !i.IsDeleted && p.State == ProposalStates.Pending
                select p.Id
            ).CountAsync(ct);

            var settings = await refs.GetSettingsAsync(ct);

            return Results.Ok(new
            {
                mode = "Standalone",
                openItems = openCount,
                pendingOcr,
                failedOcr,
                failedIngests,
                pendingProposals,
                watchedFolder = settings.GetValueOrDefault("watched_folder", ""),
                watchedFolderEnabled = settings.GetValueOrDefault("watched_folder_enabled", "true") == "true"
            });
        });

        // --- Items ---
        api.MapGet("/items", async (
            ItemRepository repo,
            string? q,
            string? statusId,
            string? categoryId,
            string? sourceType,
            string? due,
            bool? hasAttachment,
            bool? hasPendingProposal,
            bool? includeClosed,
            bool? includeDeleted,
            string? cursor,
            int? limit,
            CancellationToken ct) =>
        {
            var filter = new ItemQueryFilter(
                Query: q,
                StatusId: statusId,
                CategoryId: categoryId,
                SourceType: sourceType,
                Due: due,
                HasAttachment: hasAttachment,
                HasPendingProposal: hasPendingProposal,
                IncludeClosed: includeClosed ?? false,
                IncludeDeleted: includeDeleted ?? false,
                Cursor: cursor,
                Limit: limit ?? 50);

            var page = await repo.SearchAsync(filter, ct);
            return Results.Ok(page);
        });

        api.MapPost("/items", async (CreateItemRequest req, ItemRepository repo, CancellationToken ct) =>
        {
            try
            {
                var input = new CreateItemInput(
                    RawLine: req.RawLine,
                    Title: req.Title,
                    Body: req.Body,
                    ParentId: req.ParentId,
                    StatusId: req.StatusId,
                    Priority: req.Priority,
                    DueOn: req.DueOn,
                    DueTime: req.DueTime,
                    CategoryIds: req.CategoryIds,
                    IsPrivate: req.Private ?? false,
                    SourceType: req.SourceType,
                    SourceApp: req.SourceApp);

                var (item, openVault) = await repo.CreateAsync(input, ct);
                if (openVault)
                {
                    return Results.Ok(new { openVault = true });
                }

                return Results.Created($"/api/items/{item!.Id}", item);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { code = "validation_error", message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        api.MapGet("/items/{id}", async (string id, ItemRepository repo, CancellationToken ct) =>
        {
            var item = await repo.GetDetailAsync(id, ct);
            return item == null
                ? Results.Json(new { code = "not_found", message = "Stavka nije pronađena." }, statusCode: StatusCodes.Status404NotFound)
                : Results.Ok(item);
        });

        api.MapPatch("/items/{id}", async (string id, UpdateItemRequest req, ItemRepository repo, CancellationToken ct) =>
        {
            try
            {
                var input = new UpdateItemInput(
                    Title: req.Title,
                    Body: req.Body,
                    StatusId: req.StatusId,
                    Priority: req.Priority,
                    DueOn: req.DueOn,
                    ClearDueOn: req.ClearDueOn ?? false,
                    DueTime: req.DueTime,
                    ClearDueTime: req.ClearDueTime ?? false,
                    AiAccess: req.AiAccess,
                    CategoryIds: req.CategoryIds);

                var updated = await repo.UpdateAsync(id, input, ct);
                return updated == null
                    ? Results.Json(new { code = "not_found", message = "Stavka nije pronađena." }, statusCode: StatusCodes.Status404NotFound)
                    : Results.Ok(updated);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { code = "validation_error", message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        api.MapDelete("/items/{id}", async (string id, ItemRepository repo, CancellationToken ct) =>
        {
            var deleted = await repo.SoftDeleteAsync(id, ct);
            return deleted
                ? Results.NoContent()
                : Results.Json(new { code = "not_found", message = "Stavka nije pronađena." }, statusCode: StatusCodes.Status404NotFound);
        });

        api.MapPost("/items/{id}/restore", async (string id, ItemRepository repo, CancellationToken ct) =>
        {
            var restored = await repo.RestoreAsync(id, ct);
            return restored == null
                ? Results.Json(new { code = "not_found", message = "Stavka nije pronađena." }, statusCode: StatusCodes.Status404NotFound)
                : Results.Ok(restored);
        });

        // --- Ingest ---
        api.MapPost("/ingest/file", async (HttpRequest request, IngestService ingest, CancellationToken ct) =>
        {
            // Allow up to slightly above 50 MB to return crisp 413 from IngestService
            var bodySizeFeature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodySizeFeature is { IsReadOnly: false })
            {
                bodySizeFeature.MaxRequestBodySize = IngestService.MaxFileSizeBytes + 2 * 1024 * 1024;
            }

            if (!request.HasFormContentType)
            {
                return Results.Json(new { code = "invalid_content_type", message = "Očekuje se multipart/form-data." },
                    statusCode: StatusCodes.Status415UnsupportedMediaType);
            }

            IFormCollection form;
            try
            {
                form = await request.ReadFormAsync(ct);
            }
            catch (InvalidDataException)
            {
                return Results.Json(new { code = "file_too_large", message = "Fajl je prevelik (maksimalno 50 MB)." },
                    statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            var file = form.Files.FirstOrDefault();
            if (file == null)
            {
                return Results.Json(new { code = "missing_file", message = "Nijedan fajl nije poslan." },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (file.Length > IngestService.MaxFileSizeBytes)
            {
                return Results.Json(new { code = "file_too_large", message = "Fajl je veći od 50 MB." },
                    statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            var isPrivate = string.Equals(form["private"].FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(form["private"].FirstOrDefault(), "1", StringComparison.Ordinal);
            var sourceApp = form["sourceApp"].FirstOrDefault() ?? SourceApps.File;
            var sourceUrl = form["sourceUrl"].FirstOrDefault();

            using var ms = new MemoryStream((int)Math.Min(file.Length, IngestService.MaxFileSizeBytes));
            await file.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();

            var outcome = await ingest.IngestFileAsync(bytes, file.FileName, sourceApp, isPrivate, sourceUrl, ct);
            if (!outcome.Success)
            {
                return Results.Json(new { code = outcome.ErrorCode, message = outcome.ErrorMessage },
                    statusCode: outcome.StatusCode);
            }

            var res = outcome.Result!;
            var payload = new
            {
                item = res.Item,
                duplicate = res.Duplicate,
                restored = res.Restored,
                attachmentsAdded = res.AttachmentsAdded
            };

            return outcome.StatusCode == StatusCodes.Status201Created
                ? Results.Created($"/api/items/{res.Item.Id}", payload)
                : Results.Ok(payload);
        }).DisableAntiforgery();

        api.MapPost("/ingest/email-json", async (EmailJsonIngestInput req, IngestService ingest, CancellationToken ct) =>
        {
            var outcome = await ingest.IngestEmailJsonAsync(req, attachments: null, ct);
            var res = outcome.Result!;
            var payload = new
            {
                item = res.Item,
                duplicate = res.Duplicate,
                restored = res.Restored,
                attachmentsAdded = res.AttachmentsAdded
            };

            return outcome.StatusCode == StatusCodes.Status201Created
                ? Results.Created($"/api/items/{res.Item.Id}", payload)
                : Results.Ok(payload);
        });

        api.MapPost("/ingest/email-bundle", async (HttpRequest request, IngestService ingest, CancellationToken ct) =>
        {
            var bodySizeFeature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodySizeFeature is { IsReadOnly: false })
            {
                bodySizeFeature.MaxRequestBodySize = IngestService.MaxFileSizeBytes + 5 * 1024 * 1024;
            }

            if (!request.HasFormContentType)
            {
                return Results.Json(new { code = "invalid_content_type", message = "Očekuje se multipart/form-data." },
                    statusCode: StatusCodes.Status415UnsupportedMediaType);
            }

            var form = await request.ReadFormAsync(ct);
            var metaRaw = form["metadata"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(metaRaw))
            {
                return Results.Json(new { code = "missing_metadata", message = "Nedostaju podaci o mailu." },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            EmailJsonIngestInput? meta;
            try
            {
                meta = System.Text.Json.JsonSerializer.Deserialize<EmailJsonIngestInput>(
                    metaRaw,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch
            {
                meta = null;
            }

            if (meta == null)
            {
                return Results.Json(new { code = "invalid_metadata", message = "Neispravan JSON format podataka o mailu." },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var parsedAtts = new List<Sidro.Core.Parsing.ParsedAttachment>();
            foreach (var f in form.Files)
            {
                if (f.Length <= 0 || f.Length > IngestService.MaxFileSizeBytes)
                    continue;
                using var ms = new MemoryStream((int)f.Length);
                await f.CopyToAsync(ms, ct);
                parsedAtts.Add(new Sidro.Core.Parsing.ParsedAttachment(
                    f.FileName,
                    string.IsNullOrWhiteSpace(f.ContentType) ? "application/octet-stream" : f.ContentType,
                    ms.ToArray()));
            }

            var outcome = await ingest.IngestEmailJsonAsync(meta, parsedAtts, ct);
            var res = outcome.Result!;
            var payload = new
            {
                item = res.Item,
                duplicate = res.Duplicate,
                restored = res.Restored,
                attachmentsAdded = res.AttachmentsAdded
            };

            return outcome.StatusCode == StatusCodes.Status201Created
                ? Results.Created($"/api/items/{res.Item.Id}", payload)
                : Results.Ok(payload);
        }).DisableAntiforgery();

        // --- Attachments ---
        api.MapGet("/attachments/{id}/content", async (
            string id,
            bool? download,
            SidroDbContext db,
            BlobStore blobs,
            HttpContext ctx,
            CancellationToken ct) =>
        {
            var att = await db.Attachments.AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == id && !a.IsDeleted, ct);
            if (att == null)
            {
                return Results.Json(new { code = "not_found", message = "Prilog nije pronađen." },
                    statusCode: StatusCodes.Status404NotFound);
            }

            var stream = blobs.OpenRead(att.Sha256);
            if (stream == null)
            {
                return Results.Json(new { code = "blob_not_synced", message = "Sadržaj priloga još nije preuzet." },
                    statusCode: StatusCodes.Status404NotFound);
            }

            // Security headers per Sidro v3 spec
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Content-Security-Policy"] = "sandbox";

            var allowInline = download != true && InlineSafeMimeTypes.Contains(att.MimeType);
            var dispositionType = allowInline ? "inline" : "attachment";
            var encodedName = Uri.EscapeDataString(att.FileName);
            ctx.Response.Headers["Content-Disposition"] = $"{dispositionType}; filename*=UTF-8''{encodedName}";

            return Results.Stream(stream, contentType: att.MimeType, enableRangeProcessing: true);
        });

        api.MapPost("/attachments/{id}/retry-ocr", async (
            string id,
            SidroDbContext db,
            OcrSignal signal,
            CancellationToken ct) =>
        {
            var att = await db.Attachments.FirstOrDefaultAsync(a => a.Id == id && !a.IsDeleted, ct);
            if (att == null)
            {
                return Results.Json(new { code = "not_found", message = "Prilog nije pronađen." },
                    statusCode: StatusCodes.Status404NotFound);
            }

            var now = SidroTime.UtcNow();
            att.TextState = AttachmentTextStates.Pending;
            att.UpdatedAt = now;
            att.Dirty = true;

            var q = await db.OcrQueue.FirstOrDefaultAsync(x => x.AttachmentId == id, ct);
            if (q == null)
            {
                db.OcrQueue.Add(new OcrQueueEntity
                {
                    AttachmentId = att.Id,
                    ItemId = att.ItemId,
                    Sha256 = att.Sha256,
                    MimeType = att.MimeType,
                    State = "pending",
                    EnqueuedAt = now,
                    UpdatedAt = now
                });
            }
            else
            {
                q.State = "pending";
                q.LastError = null;
                q.UpdatedAt = now;
            }

            await db.SaveChangesAsync(ct);
            signal.Notify(id);
            return Results.Ok(new { queued = true });
        });

        // --- Categories ---
        api.MapGet("/categories", async (ReferenceRepository refs, CancellationToken ct) =>
            Results.Ok(await refs.GetCategoriesAsync(ct)));

        api.MapPost("/categories", async (CategoryWriteRequest req, ReferenceRepository refs, CancellationToken ct) =>
        {
            try
            {
                var created = await refs.CreateCategoryAsync(
                    req.Name ?? "", req.Color ?? "#0D9488", req.AllowAi ?? true, req.ParentId, req.SortOrder ?? 0, ct);
                return Results.Created($"/api/categories/{created.Id}", created);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { code = "validation_error", message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        api.MapPatch("/categories/{id}", async (string id, CategoryWriteRequest req, ReferenceRepository refs, CancellationToken ct) =>
        {
            var updated = await refs.UpdateCategoryAsync(id, req.Name, req.Color, req.AllowAi, req.ParentId, req.SortOrder, ct);
            return updated == null
                ? Results.Json(new { code = "not_found", message = "Kategorija nije pronađena." }, statusCode: StatusCodes.Status404NotFound)
                : Results.Ok(updated);
        });

        api.MapDelete("/categories/{id}", async (string id, ReferenceRepository refs, CancellationToken ct) =>
        {
            var deleted = await refs.DeleteCategoryAsync(id, ct);
            return deleted
                ? Results.NoContent()
                : Results.Json(new { code = "not_found", message = "Kategorija nije pronađena." }, statusCode: StatusCodes.Status404NotFound);
        });

        // --- Statuses ---
        api.MapGet("/statuses", async (ReferenceRepository refs, CancellationToken ct) =>
            Results.Ok(await refs.GetStatusesAsync(ct)));

        api.MapPost("/statuses", async (StatusWriteRequest req, ReferenceRepository refs, CancellationToken ct) =>
        {
            try
            {
                var created = await refs.CreateStatusAsync(
                    req.Name ?? "", req.Color ?? "#4A5568", req.IsDefault ?? false, req.IsClosed ?? false, req.SortOrder ?? 0, ct);
                return Results.Created($"/api/statuses/{created.Id}", created);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { code = "validation_error", message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        api.MapPatch("/statuses/{id}", async (string id, StatusWriteRequest req, ReferenceRepository refs, CancellationToken ct) =>
        {
            var updated = await refs.UpdateStatusAsync(id, req.Name, req.Color, req.IsDefault, req.IsClosed, req.SortOrder, ct);
            return updated == null
                ? Results.Json(new { code = "not_found", message = "Status nije pronađen." }, statusCode: StatusCodes.Status404NotFound)
                : Results.Ok(updated);
        });

        api.MapDelete("/statuses/{id}", async (string id, ReferenceRepository refs, CancellationToken ct) =>
        {
            try
            {
                var deleted = await refs.DeleteStatusAsync(id, ct);
                return deleted
                    ? Results.NoContent()
                    : Results.Json(new { code = "not_found", message = "Status nije pronađen ili je podrazumijevani." }, statusCode: StatusCodes.Status404NotFound);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { code = "conflict", message = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
        });

        // --- Privacy Rules ---
        api.MapGet("/privacy-rules", async (ReferenceRepository refs, CancellationToken ct) =>
            Results.Ok(await refs.GetPrivacyRulesAsync(ct)));

        api.MapPost("/privacy-rules", async (PrivacyRuleRequest req, ReferenceRepository refs, CancellationToken ct) =>
        {
            try
            {
                var created = await refs.CreatePrivacyRuleAsync(req.MatchType ?? "", req.Pattern ?? "", req.AiAccess ?? "deny", ct);
                return Results.Created($"/api/privacy-rules/{created.Id}", created);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { code = "validation_error", message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        api.MapDelete("/privacy-rules/{id}", async (string id, ReferenceRepository refs, CancellationToken ct) =>
        {
            var deleted = await refs.DeletePrivacyRuleAsync(id, ct);
            return deleted
                ? Results.NoContent()
                : Results.Json(new { code = "not_found", message = "Pravilo nije pronađeno." }, statusCode: StatusCodes.Status404NotFound);
        });

        // --- Settings ---
        api.MapGet("/settings", async (ReferenceRepository refs, CancellationToken ct) =>
        {
            var all = await refs.GetSettingsAsync(ct);
            var hasAutoTriageKey = !string.IsNullOrWhiteSpace(all.GetValueOrDefault("auto_triage_api_key"));
            // Never return secret hashes or raw API/device tokens
            all.Remove("ext_token_hash");
            all.Remove("server_password_hash");
            all.Remove("server_totp_secret");
            all.Remove("sync_device_token");
            all.Remove("auto_triage_api_key");
            all["auto_triage_has_key"] = hasAutoTriageKey ? "true" : "false";
            return Results.Ok(all);
        });

        api.MapPut("/settings", async (
            Dictionary<string, string> updates,
            ReferenceRepository refs,
            IHotkeyRebindHandler hotkeyHandler,
            CancellationToken ct) =>
        {
            var allowedKeys = new HashSet<string>(StringComparer.Ordinal)
            {
                "hotkey", "watched_folder", "watched_folder_enabled",
                "ai_default_manual", "ai_default_email", "ai_default_pdf",
                "ocr_languages",
                "backup_folder", "backup_enabled",
                "auto_triage_enabled", "auto_triage_url", "auto_triage_model", "auto_triage_api_key"
            };

            string? normalizedHotkey = null;
            if (updates.TryGetValue("hotkey", out var requestedHotkey))
            {
                var applyResult = hotkeyHandler.TryApplyHotkey(requestedHotkey ?? string.Empty);
                if (applyResult.Supported && !applyResult.Registered)
                {
                    return Results.Json(
                        new
                        {
                            code = "hotkey_conflict",
                            message = applyResult.Message ?? $"Prečica '{requestedHotkey}' nije uspjela. Pokušaj drugu kombinaciju."
                        },
                        statusCode: StatusCodes.Status409Conflict);
                }
                normalizedHotkey = applyResult.ActiveHotkey;
            }

            foreach (var (k, v) in updates)
            {
                if (!allowedKeys.Contains(k)) continue;
                // Keep existing auto_triage_api_key if UI sends empty placeholder
                if (k == "auto_triage_api_key" && string.IsNullOrWhiteSpace(v))
                    continue;
                var val = k == "hotkey" && !string.IsNullOrWhiteSpace(normalizedHotkey)
                    ? normalizedHotkey
                    : (v ?? string.Empty);
                await refs.SetSettingAsync(k, val, ct);
            }

            var all = await refs.GetSettingsAsync(ct);
            var hasAutoTriageKey = !string.IsNullOrWhiteSpace(all.GetValueOrDefault("auto_triage_api_key"));
            all.Remove("ext_token_hash");
            all.Remove("server_password_hash");
            all.Remove("server_totp_secret");
            all.Remove("sync_device_token");
            all.Remove("auto_triage_api_key");
            all["auto_triage_has_key"] = hasAutoTriageKey ? "true" : "false";
            return Results.Ok(all);
        });

        // --- Failed Ingests & OCR Retry ---
        api.MapGet("/failed-ingests", async (ReferenceRepository refs, SidroDbContext db, CancellationToken ct) =>
        {
            var ingests = await refs.GetFailedIngestsAsync(ct);
            var failedOcr = await (
                from a in db.Attachments.AsNoTracking()
                join i in db.Items.AsNoTracking() on a.ItemId equals i.Id
                join q in db.OcrQueue.AsNoTracking() on a.Id equals q.AttachmentId into qj
                from q in qj.DefaultIfEmpty()
                where !a.IsDeleted && !i.IsDeleted && a.TextState == AttachmentTextStates.Failed
                select new
                {
                    attachmentId = a.Id,
                    itemId = a.ItemId,
                    itemTitle = i.Title,
                    fileName = a.FileName,
                    reason = q != null && q.LastError != null ? q.LastError : "OCR obrada nije uspjela.",
                    createdAt = a.CreatedAt
                }
            ).ToListAsync(ct);

            return Results.Ok(new { failedIngests = ingests, failedOcr });
        });

        api.MapPost("/failed-ingests/{id}/retry", async (string id, SidroDbContext db, IngestService ingest, ReferenceRepository refs, CancellationToken ct) =>
        {
            var entry = await db.FailedIngests.FirstOrDefaultAsync(f => f.Id == id && !f.Resolved, ct);
            if (entry == null)
                return Results.Json(new { code = "not_found", message = "Zapis nije pronađen." }, statusCode: StatusCodes.Status404NotFound);

            if (string.IsNullOrEmpty(entry.StoredPath) || !File.Exists(entry.StoredPath))
                return Results.Json(new { code = "file_missing", message = "Izvorni fajl više nije dostupan na disku." }, statusCode: StatusCodes.Status404NotFound);

            var bytes = await File.ReadAllBytesAsync(entry.StoredPath, ct);
            var outcome = await ingest.IngestFileAsync(bytes, entry.FileName, entry.SourceApp, entry.IsPrivate, null, ct);

            if (outcome.Success)
            {
                await refs.MarkFailedIngestResolvedAsync(id, ct);
                try { File.Delete(entry.StoredPath); } catch { /* ignore */ }
                return Results.Ok(new { retried = true, item = outcome.Result!.Item });
            }

            return Results.Json(new { code = outcome.ErrorCode, message = outcome.ErrorMessage }, statusCode: outcome.StatusCode);
        });

        api.MapDelete("/failed-ingests/{id}", async (string id, ReferenceRepository refs, SidroDbContext db, CancellationToken ct) =>
        {
            var entry = await db.FailedIngests.FirstOrDefaultAsync(f => f.Id == id, ct);
            if (entry == null)
                return Results.Json(new { code = "not_found", message = "Zapis nije pronađen." }, statusCode: StatusCodes.Status404NotFound);

            await refs.MarkFailedIngestResolvedAsync(id, ct);
            if (!string.IsNullOrEmpty(entry.StoredPath) && File.Exists(entry.StoredPath))
            {
                try { File.Delete(entry.StoredPath); } catch { /* ignore */ }
            }
            return Results.NoContent();
        });

        // --- AI Proposals (Phase 5) ---
        api.MapGet("/proposals", async (string? state, Sidro.Mcp.ProposalService proposals, CancellationToken ct) =>
            Results.Ok(await proposals.ListAsync(state, ct)));

        api.MapPost("/proposals/{id}/decide", async (
            string id,
            Sidro.Mcp.DecideProposalRequest req,
            Sidro.Mcp.ProposalService proposals,
            ItemRepository items,
            CancellationToken ct) =>
        {
            try
            {
                var result = await proposals.DecideAsync(id, req, ct);
                if (result == null)
                    return Results.Json(new { code = "not_found", message = "Prijedlog nije pronađen." }, statusCode: StatusCodes.Status404NotFound);

                var updatedItem = await items.GetDetailAsync(result.Proposal.ItemId, ct);
                return Results.Ok(new
                {
                    proposal = result.Proposal,
                    subtasksCreated = result.SubtasksCreated,
                    item = updatedItem
                });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { code = "conflict", message = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.Json(new { code = "not_found", message = ex.Message }, statusCode: StatusCodes.Status404NotFound);
            }
        });

        // --- AI / MCP Connections (Phase 5) ---
        api.MapGet("/ai-connections", async (Sidro.Mcp.AiConnectionService conns, CancellationToken ct) =>
            Results.Ok(await conns.ListAsync(ct)));

        api.MapPost("/ai-connections", async (
            CreateAiConnectionRequest req,
            Sidro.Mcp.AiConnectionService conns,
            ReferenceRepository refs,
            HttpContext ctx,
            CancellationToken ct) =>
        {
            try
            {
                var created = await conns.CreateAsync(req.Name ?? "", req.AllowWrite ?? false, ct);
                await refs.WriteAuditAsync("mcp_token_created", "local", created.Connection.Id, created.Connection.Name, ct);
                var mcpEndpoint = $"{ctx.Request.Scheme}://{ctx.Request.Host}/mcp";
                return Results.Created($"/api/ai-connections/{created.Connection.Id}", new
                {
                    connection = created.Connection,
                    token = created.PlainToken,
                    mcpEndpoint
                });
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { code = "validation_error", message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        api.MapPatch("/ai-connections/{id}", async (
            string id,
            UpdateAiConnectionRequest req,
            Sidro.Mcp.AiConnectionService conns,
            ReferenceRepository refs,
            CancellationToken ct) =>
        {
            var updated = await conns.UpdateWriteScopeAsync(id, req.AllowWrite, ct);
            if (updated == null)
                return Results.Json(new { code = "not_found", message = "AI konekcija nije pronađena." }, statusCode: StatusCodes.Status404NotFound);

            await refs.WriteAuditAsync("mcp_token_updated", "local", id, req.AllowWrite ? "write:on" : "write:off", ct);
            return Results.Ok(updated);
        });

        api.MapDelete("/ai-connections/{id}", async (
            string id,
            Sidro.Mcp.AiConnectionService conns,
            ReferenceRepository refs,
            CancellationToken ct) =>
        {
            var revoked = await conns.RevokeAsync(id, ct);
            if (!revoked)
                return Results.Json(new { code = "not_found", message = "AI konekcija nije pronađena." }, statusCode: StatusCodes.Status404NotFound);

            await refs.WriteAuditAsync("mcp_token_revoked", "local", id, null, ct);
            return Results.NoContent();
        });

        // --- Audit Log (Phase 5 & 6, zero content/secrets) ---
        api.MapGet("/audit-log", async (int? limit, SidroDbContext db, CancellationToken ct) =>
        {
            var take = Math.Clamp(limit ?? 50, 1, 200);
            var rows = await db.AuditLogs.AsNoTracking()
                .OrderByDescending(a => a.Id)
                .Take(take)
                .ToListAsync(ct);
            return Results.Ok(rows);
        });

        // --- Vault Ciphertext API (Phase 6 — strictly ciphertext only, zero plaintext/keys on server) ---
        api.MapGet("/vault/meta", async (Sidro.Vault.VaultStore vault, CancellationToken ct) =>
        {
            var meta = await vault.GetMetaAsync(ct);
            return meta == null
                ? Results.Json(new { code = "not_found", message = "Sef još nije kreiran." }, statusCode: StatusCodes.Status404NotFound)
                : Results.Ok(meta);
        });

        api.MapPut("/vault/meta", async (Sidro.Vault.VaultMetaRecord meta, Sidro.Vault.VaultStore vault, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(meta.Salt) ||
                string.IsNullOrWhiteSpace(meta.WrappedVkPassword) ||
                string.IsNullOrWhiteSpace(meta.WrappedVkRecovery))
            {
                return Results.Json(new { code = "validation_error", message = "Nedostaju obavezni šifrovani meta podaci Sefa." },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var now = SidroTime.UtcNow();
            meta.Id = "vault";
            if (string.IsNullOrWhiteSpace(meta.Kdf)) meta.Kdf = "argon2id";
            if (string.IsNullOrWhiteSpace(meta.CreatedAt)) meta.CreatedAt = now;
            meta.UpdatedAt = now;
            if (string.IsNullOrWhiteSpace(meta.UpdatedBy)) meta.UpdatedBy = "api";
            meta.Dirty = true;

            var saved = await vault.SaveMetaAsync(meta, rejectDifferentExisting: true, ct);
            if (!saved)
            {
                return Results.Json(new { code = "vault_meta_conflict", message = "Već postoji drugi Sef. Prvo povuci postojeći Sef." },
                    statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Ok(meta);
        });

        api.MapGet("/vault/items", async (Sidro.Vault.VaultStore vault, CancellationToken ct) =>
            Results.Ok(await vault.GetItemsAsync(includeDeleted: false, ct)));

        api.MapPost("/vault/items", async (Sidro.Vault.VaultItemCipherRecord item, Sidro.Vault.VaultStore vault, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(item.PayloadEncrypted) || string.IsNullOrWhiteSpace(item.Nonce))
            {
                return Results.Json(new { code = "validation_error", message = "Šifrat i nonce su obavezni." },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var now = SidroTime.UtcNow();
            if (string.IsNullOrWhiteSpace(item.Id)) item.Id = SidroIds.NewManualId();
            if (string.IsNullOrWhiteSpace(item.CreatedAt)) item.CreatedAt = now;
            item.UpdatedAt = now;
            if (string.IsNullOrWhiteSpace(item.UpdatedBy)) item.UpdatedBy = "api";
            item.IsDeleted = false;
            item.Dirty = true;

            await vault.UpsertItemAsync(item, ct);
            return Results.Created($"/api/vault/items/{item.Id}", item);
        });

        api.MapPut("/vault/items/{id}", async (string id, Sidro.Vault.VaultItemCipherRecord item, Sidro.Vault.VaultStore vault, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(item.PayloadEncrypted) || string.IsNullOrWhiteSpace(item.Nonce))
            {
                return Results.Json(new { code = "validation_error", message = "Šifrat i nonce su obavezni." },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var now = SidroTime.UtcNow();
            item.Id = id;
            if (string.IsNullOrWhiteSpace(item.CreatedAt)) item.CreatedAt = now;
            item.UpdatedAt = now;
            if (string.IsNullOrWhiteSpace(item.UpdatedBy)) item.UpdatedBy = "api";
            item.Dirty = true;

            await vault.UpsertItemAsync(item, ct);
            return Results.Ok(item);
        });

        api.MapDelete("/vault/items/{id}", async (string id, Sidro.Vault.VaultStore vault, CancellationToken ct) =>
        {
            var deleted = await vault.SoftDeleteItemAsync(id, "api", ct);
            return deleted
                ? Results.NoContent()
                : Results.Json(new { code = "not_found", message = "Zapis u Sefu nije pronađen." }, statusCode: StatusCodes.Status404NotFound);
        });

        // --- Devices Pairing (Phase 7) ---
        api.MapPost("/devices/pair", async (PairDeviceRequest req, ServerAccountService accounts, ReferenceRepository refs, CancellationToken ct) =>
        {
            try
            {
                var paired = await accounts.PairDeviceAsync(req.Name ?? "", req.Platform ?? "desktop", ct);
                await refs.WriteAuditAsync("device_paired", "local", paired.Device.Id, paired.Device.Name, ct);
                return Results.Created($"/api/devices/{paired.Device.Id}", paired);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { code = "validation_error", message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        api.MapGet("/devices", async (ServerAccountService accounts, CancellationToken ct) =>
            Results.Ok(await accounts.ListDevicesAsync(ct)));

        api.MapDelete("/devices/{id}", async (string id, ServerAccountService accounts, ReferenceRepository refs, CancellationToken ct) =>
        {
            var revoked = await accounts.RevokeDeviceAsync(id, ct);
            if (!revoked)
                return Results.Json(new { code = "not_found", message = "Uređaj nije pronađen." }, statusCode: StatusCodes.Status404NotFound);
            await refs.WriteAuditAsync("device_revoked", "local", id, null, ct);
            return Results.NoContent();
        });

        // --- Sync Protocol (Phase 7) ---
        api.MapPost("/sync/push", async (SyncPushRequest req, SyncServerService sync, HttpContext ctx, CancellationToken ct) =>
        {
            try
            {
                var deviceId = ctx.Items[SidroSecurityMiddleware.DeviceIdItemKey]?.ToString();
                var res = await sync.PushAsync(req, deviceId, ct);
                return Results.Ok(res);
            }
            catch (SchemaMismatchException ex)
            {
                return Results.Json(new { code = "schema_mismatch", message = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { code = "validation_error", message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        api.MapGet("/sync/pull", async (long? since, int? limit, int? schemaVersion, SyncServerService sync, HttpContext ctx, CancellationToken ct) =>
        {
            try
            {
                var deviceId = ctx.Items[SidroSecurityMiddleware.DeviceIdItemKey]?.ToString();
                var res = await sync.PullAsync(
                    since ?? 0,
                    limit ?? SyncServerService.MaxBatchSize,
                    schemaVersion ?? SidroDatabaseInitializer.CurrentSchemaVersion,
                    deviceId,
                    ct);
                return Results.Ok(res);
            }
            catch (SchemaMismatchException ex)
            {
                return Results.Json(new { code = "schema_mismatch", message = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
        });

        api.MapGet("/sync/conflicts", async (SyncServerService sync, CancellationToken ct) =>
            Results.Ok(await sync.ListConflictsAsync(ct)));

        api.MapPost("/sync/conflicts/{id}/restore", async (string id, SyncServerService sync, ReferenceRepository refs, CancellationToken ct) =>
        {
            try
            {
                var restored = await sync.RestoreConflictAsync(id, ct);
                if (restored == null)
                    return Results.Json(new { code = "not_found", message = "Konflikt nije pronađen." }, statusCode: StatusCodes.Status404NotFound);
                await refs.WriteAuditAsync("conflict_restored", "local", id, restored.TableName, ct);
                return Results.Ok(restored);
            }
            catch (NotSupportedException ex)
            {
                return Results.Json(new { code = "not_supported", message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        api.MapGet("/sync/status", async (SyncClientService client, CancellationToken ct) =>
            Results.Ok(await client.GetStatusAsync(mode, ct)));

        api.MapPost("/sync/configure", async (ConfigureSyncRequest req, SyncClientService client, CancellationToken ct) =>
        {
            await client.ConfigureRemoteAsync(req.ServerUrl, req.DeviceToken, ct);
            return Results.Ok(await client.GetStatusAsync(mode, ct));
        });

        api.MapPost("/sync/now", async (SyncClientService client, CancellationToken ct) =>
        {
            try
            {
                var summary = await client.SyncWithConfiguredServerAsync(ct);
                return Results.Ok(summary);
            }
            catch (SchemaMismatchException ex)
            {
                return Results.Json(new { code = "schema_mismatch", message = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception ex)
            {
                return Results.Json(new { code = "sync_error", message = ex.Message }, statusCode: StatusCodes.Status400BadRequest);
            }
        });

        // --- Content-Addressed Blobs Sync (Phase 7) ---
        api.MapMethods("/blobs/{sha256}", ["HEAD"], (string sha256, BlobStore blobs) =>
        {
            if (sha256.Length != 64 || !blobs.Exists(sha256))
                return Results.NotFound();
            return Results.Ok();
        });

        api.MapGet("/blobs/{sha256}", (string sha256, BlobStore blobs, HttpContext ctx) =>
        {
            if (sha256.Length != 64)
                return Results.Json(new { code = "invalid_hash", message = "Neispravan SHA-256 heš." }, statusCode: StatusCodes.Status400BadRequest);

            var stream = blobs.OpenRead(sha256);
            if (stream == null)
                return Results.Json(new { code = "not_found", message = "Prilog nije pronađen na serveru." }, statusCode: StatusCodes.Status404NotFound);

            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Content-Security-Policy"] = "sandbox";
            return Results.Stream(stream, "application/octet-stream", enableRangeProcessing: true);
        });

        api.MapPut("/blobs/{sha256}", async (string sha256, HttpRequest req, BlobStore blobs, SidroDbContext db, CancellationToken ct) =>
        {
            if (sha256.Length != 64)
                return Results.Json(new { code = "invalid_hash", message = "Neispravan SHA-256 heš." }, statusCode: StatusCodes.Status400BadRequest);

            using var ms = new MemoryStream();
            await req.Body.CopyToAsync(ms, ct);
            if (ms.Length > IngestService.MaxFileSizeBytes)
                return Results.Json(new { code = "file_too_large", message = "Prilog prelazi 50 MB." }, statusCode: StatusCodes.Status413PayloadTooLarge);

            var bytes = ms.ToArray();
            var actualHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            if (!string.Equals(actualHash, sha256, StringComparison.OrdinalIgnoreCase))
            {
                return Results.Json(new { code = "hash_mismatch", message = "SHA-256 heš sadržaja ne odgovara traženom hešu." },
                    statusCode: StatusCodes.Status422UnprocessableEntity);
            }

            await blobs.SaveAsync(bytes, ct);
            var existing = await db.BlobStates.FirstOrDefaultAsync(b => b.Sha256 == actualHash, ct);
            if (existing == null)
            {
                db.BlobStates.Add(new BlobStateEntity { Sha256 = actualHash, Present = true, SizeBytes = bytes.Length, UpdatedAt = SidroTime.UtcNow() });
            }
            else
            {
                existing.Present = true;
                existing.SizeBytes = bytes.Length;
                existing.UpdatedAt = SidroTime.UtcNow();
            }
            await db.SaveChangesAsync(ct);

            return Results.Created($"/api/blobs/{actualHash}", new { sha256 = actualHash, sizeBytes = bytes.Length });
        });

        // --- Backup, Restore & Readable Export (Phase 10) ---
        api.MapGet("/backups", async (BackupService backup, CancellationToken ct) =>
        {
            var folder = await backup.GetBackupDirectoryAsync(ct);
            var snapshots = await backup.ListBackupsAsync(ct: ct);
            return Results.Ok(new { folder, snapshots });
        });

        api.MapPost("/backup", async (BackupService backup, CancellationToken ct) =>
        {
            var result = await backup.CreateBackupAsync("manual", ct: ct);
            return Results.Ok(result);
        });

        api.MapPost("/backups/restore", async (RestoreBackupRequest req, BackupService backup, CancellationToken ct) =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(req.SnapshotId))
                    return Results.Json(new { code = "validation_error", message = "SnapshotId je obavezan." }, statusCode: StatusCodes.Status400BadRequest);

                var res = await backup.RestoreIntoCurrentAsync(req.SnapshotId, ct: ct);
                return Results.Ok(res);
            }
            catch (Exception ex) when (ex is FileNotFoundException or ArgumentException)
            {
                return Results.Json(new { code = "not_found", message = ex.Message }, statusCode: StatusCodes.Status404NotFound);
            }
        });

        api.MapGet("/export", async (BackupService backup, CancellationToken ct) =>
        {
            var zipBytes = await backup.ExportReadableZipAsync(ct);
            var fileName = $"sidro-izvoz-{DateTime.UtcNow:yyyy-MM-dd}.zip";
            return Results.File(zipBytes, "application/zip", fileName);
        });
    }

    public sealed record ExchangeCodeRequest(string? Code);
    public sealed record LoginRequest(string? Password, string? TotpCode);
    public sealed record ConfigureAccountRequest(string? Password, string? TotpSecret);
    public sealed record PairDeviceRequest(string? Name, string? Platform);
    public sealed record ConfigureSyncRequest(string? ServerUrl, string? DeviceToken);
    public sealed record RestoreBackupRequest(string? SnapshotId);

    public sealed record CreateItemRequest(
        string? RawLine,
        string? Title,
        string? Body,
        string? ParentId,
        string? StatusId,
        int? Priority,
        string? DueOn,
        string? DueTime,
        IReadOnlyList<string>? CategoryIds,
        bool? Private,
        string? SourceType,
        string? SourceApp);

    public sealed record UpdateItemRequest(
        string? Title,
        string? Body,
        string? StatusId,
        int? Priority,
        string? DueOn,
        bool? ClearDueOn,
        string? DueTime,
        bool? ClearDueTime,
        string? AiAccess,
        IReadOnlyList<string>? CategoryIds);

    public sealed record CategoryWriteRequest(string? Name, string? Color, bool? AllowAi, string? ParentId, int? SortOrder);
    public sealed record StatusWriteRequest(string? Name, string? Color, bool? IsDefault, bool? IsClosed, int? SortOrder);
    public sealed record PrivacyRuleRequest(string? MatchType, string? Pattern, string? AiAccess);
    public sealed record CreateAiConnectionRequest(string? Name, bool? AllowWrite);
    public sealed record UpdateAiConnectionRequest(bool AllowWrite);
}
