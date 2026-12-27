using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.FileProviders;
using Serilog;
using Sidro.Api.Endpoints;
using Sidro.Api.Security;
using Sidro.Api.Services;
using Sidro.Data;
using Sidro.Mcp;

namespace Sidro.Api;

public sealed class SidroHostConfig
{
    public string Mode { get; set; } = "Standalone"; // Standalone | Server
    public string ListenUrl { get; set; } = "http://127.0.0.1:5180";
    public string? DataDirectory { get; set; }
    public string? WebRootPath { get; set; }
    public string? TessdataDirectory { get; set; }
    public string? FixedLocalApiKey { get; set; }
    public bool RequireHostValidation { get; set; } = true;
    public bool EnableWatchedFolder { get; set; } = true;
    public bool EnableOcrWorker { get; set; } = true;
    public bool EnableBackgroundWorkers { get; set; } = true;
    public IHotkeyRebindHandler? HotkeyRebindHandler { get; set; }
}

public static class SidroApiHost
{
    public static WebApplication Build(string[] args, SidroHostConfig? hostConfig = null)
    {
        hostConfig ??= new SidroHostConfig();

        var builder = WebApplication.CreateBuilder(args);

        var mode = builder.Configuration["Sidro:Mode"] ?? hostConfig.Mode;
        var isServerMode = string.Equals(mode, "Server", StringComparison.OrdinalIgnoreCase);

        var dataDir = hostConfig.DataDirectory
                      ?? builder.Configuration["Sidro:DataDirectory"]
                      ?? SidroDataOptions.GetDefaultDataDirectory();

        var dataOptions = new SidroDataOptions
        {
            DataDirectory = dataDir,
            TessdataDirectory = hostConfig.TessdataDirectory
                                ?? builder.Configuration["Sidro:TessdataDirectory"]
                                ?? Path.Combine(AppContext.BaseDirectory, "tessdata")
        };

        var authOptions = new SidroAuthOptions
        {
            FixedLocalApiKey = hostConfig.FixedLocalApiKey ?? builder.Configuration["Sidro:LocalApiKey"],
            RequireHostValidation = !isServerMode &&
                                    hostConfig.RequireHostValidation &&
                                    !string.Equals(builder.Configuration["Sidro:DisableHostValidation"], "true", StringComparison.OrdinalIgnoreCase)
        };

        var logDir = Path.Combine(dataDir, "logs");
        Directory.CreateDirectory(logDir);

        builder.Host.UseSerilog((ctx, lc) => lc
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
            .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .WriteTo.File(Path.Combine(logDir, "sidro-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14));

        var listenUrl = builder.Configuration["Sidro:ListenUrl"] ?? hostConfig.ListenUrl;
        if (!string.IsNullOrWhiteSpace(listenUrl))
        {
            builder.WebHost.UseUrls(listenUrl);
        }

        builder.Services.Configure<ForwardedHeadersOptions>(opts =>
        {
            opts.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
            opts.KnownIPNetworks.Clear();
            opts.KnownProxies.Clear();
        });

        builder.Services.AddSidroData(dataOptions);
        builder.Services.AddSingleton(new Sidro.Vault.VaultOptions
        {
            VaultDbPath = Path.Combine(dataOptions.DataDirectory, "sidro-vault.db"),
            DeviceId = isServerMode ? "server" : "local"
        });
        builder.Services.AddSingleton<Sidro.Vault.VaultStore>();
        builder.Services.AddSidroMcp();
        builder.Services.AddSingleton(authOptions);
        builder.Services.AddSingleton(sp => new SidroAuthService(authOptions, dataOptions.DataDirectory));
        builder.Services.AddScoped<ServerAccountService>();
        builder.Services.AddScoped<SyncServerService>();
        builder.Services.AddScoped<SyncClientService>();
        builder.Services.AddScoped<BackupService>();
        builder.Services.AddSingleton<OcrSignal>();
        builder.Services.AddSingleton<IOcrEngine, TesseractOcrEngine>();
        builder.Services.AddSingleton<IHotkeyRebindHandler>(hostConfig.HotkeyRebindHandler ?? new NoOpHotkeyRebindHandler());
        builder.Services.AddScoped<IngestService>();

        if (hostConfig.EnableOcrWorker && !string.Equals(builder.Configuration["Sidro:DisableOcrWorker"], "true", StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.AddSingleton<OcrBackgroundService>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<OcrBackgroundService>());
        }

        if (!isServerMode && hostConfig.EnableWatchedFolder && !string.Equals(builder.Configuration["Sidro:DisableWatchedFolder"], "true", StringComparison.OrdinalIgnoreCase))
        {
            builder.Services.AddHostedService<WatchedFolderService>();
        }

        if (hostConfig.EnableBackgroundWorkers)
        {
            builder.Services.AddHostedService<BackupBackgroundService>();
            builder.Services.AddHostedService<AutoTriageBackgroundService>();
            if (!isServerMode)
            {
                builder.Services.AddHostedService<SyncBackgroundService>();
            }
        }

        var extraOrigins = (builder.Configuration["Sidro:AllowedOrigins"] ?? string.Empty)
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(o => o.TrimEnd('/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        builder.Services.AddCors(options =>
        {
            options.AddDefaultPolicy(policy =>
            {
                policy.SetIsOriginAllowed(origin =>
                    origin.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                    origin.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase) ||
                    origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
                    origin.StartsWith("edge-extension://", StringComparison.OrdinalIgnoreCase) ||
                    extraOrigins.Contains(origin.TrimEnd('/')))
                    .AllowAnyHeader()
                    .AllowAnyMethod()
                    .AllowCredentials();
            });
        });

        var app = builder.Build();

        // Initialize SQLite schema, WAL, FTS5, views, and seeds before serving requests
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SidroDbContext>();
            SidroDatabaseInitializer.InitializeAsync(db, dataOptions).GetAwaiter().GetResult();

            var vaultStore = app.Services.GetRequiredService<Sidro.Vault.VaultStore>();
            vaultStore.EnsureInitializedAsync().GetAwaiter().GetResult();

            var refs = scope.ServiceProvider.GetRequiredService<ReferenceRepository>();
            var settings = refs.GetSettingsAsync().GetAwaiter().GetResult();
            if (settings.TryGetValue("ext_token_hash", out var extHash))
            {
                var auth = app.Services.GetRequiredService<SidroAuthService>();
                auth.SetExtensionKeyHashHex(extHash);
            }

            // Optional bootstrap password in Server mode (Sidro:AccountPassword env var)
            var bootstrapPassword = builder.Configuration["Sidro:AccountPassword"];
            if (!string.IsNullOrWhiteSpace(bootstrapPassword))
            {
                var acct = scope.ServiceProvider.GetRequiredService<ServerAccountService>();
                if (!acct.IsAccountConfiguredAsync().GetAwaiter().GetResult())
                {
                    acct.ConfigureAccountPasswordAsync(bootstrapPassword, builder.Configuration["Sidro:TotpSecret"])
                        .GetAwaiter().GetResult();
                }
            }
        }

        app.UseForwardedHeaders();
        app.UseCors();
        app.UseMiddleware<SidroSecurityMiddleware>();

        app.MapSidroApi(isServerMode ? "Server" : "Standalone");
        app.MapMcp("/mcp");

        // Serve static React Web UI if present
        var webRoot = hostConfig.WebRootPath
                      ?? Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (!Directory.Exists(webRoot))
        {
            var contentWwwroot = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
            if (Directory.Exists(contentWwwroot))
                webRoot = contentWwwroot;
        }

        if (Directory.Exists(webRoot))
        {
            var fileProvider = new PhysicalFileProvider(webRoot);
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = fileProvider,
                OnPrepareResponse = ctx =>
                {
                    var name = ctx.File.Name;
                    if (name.Equals("index.html", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("sw.js", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("manifest.webmanifest", StringComparison.OrdinalIgnoreCase))
                    {
                        ctx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
                        ctx.Context.Response.Headers.Pragma = "no-cache";
                    }
                    else if (ctx.Context.Request.Path.StartsWithSegments("/assets"))
                    {
                        ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                    }
                }
            });

            var indexPath = Path.Combine(webRoot, "index.html");
            if (File.Exists(indexPath))
            {
                // Safety net if Android Web Share Target POST hits backend before Service Worker activates
                app.MapPost("/share-target", (HttpContext ctx) =>
                {
                    ctx.Response.Headers.Location = "/?share_retry=1";
                    ctx.Response.StatusCode = StatusCodes.Status303SeeOther;
                    return Task.CompletedTask;
                });

                app.MapFallback(async ctx =>
                {
                    if (ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Path.StartsWithSegments("/mcp"))
                    {
                        await SidroSecurityMiddleware.WriteErrorAsync(ctx, StatusCodes.Status404NotFound, "not_found", "Ruta nije pronađena.");
                        return;
                    }
                    ctx.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
                    ctx.Response.Headers.Pragma = "no-cache";
                    ctx.Response.ContentType = "text/html; charset=utf-8";
                    await ctx.Response.SendFileAsync(indexPath);
                });
            }
        }

        return app;
    }
}
