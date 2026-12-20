using System.Text.Json;

namespace Sidro.Api.Security;

public sealed class SidroSecurityMiddleware
{
    public const string ActorItemKey = "SidroActor";
    private static readonly HashSet<string> MutatingMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "POST", "PUT", "PATCH", "DELETE"
    };

    private readonly RequestDelegate _next;
    private readonly SidroAuthService _auth;
    private readonly SidroAuthOptions _options;

    public SidroSecurityMiddleware(RequestDelegate next, SidroAuthService auth, SidroAuthOptions options)
    {
        _next = next;
        _auth = auth;
        _options = options;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // 1. Host header validation for local API (blocks DNS rebinding)
        if (_options.RequireHostValidation)
        {
            var host = context.Request.Host.Host;
            if (!string.IsNullOrEmpty(host) &&
                !string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "invalid_host", "Nevažeće Host zaglavlje.");
                return;
            }
        }

        var path = context.Request.Path.Value ?? string.Empty;
        var isMcpRoute = path.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase);
        var isApiRoute = path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(path, "/api", StringComparison.OrdinalIgnoreCase);

        if (!isApiRoute && !isMcpRoute)
        {
            await _next(context);
            return;
        }

        // Allow CORS preflight
        if (HttpMethods.IsOptions(context.Request.Method))
        {
            await _next(context);
            return;
        }

        // Dedicated MCP Bearer token authentication (with 60 req/min rate limiting, no cookie/CSRF)
        if (isMcpRoute)
        {
            var authHeader = context.Request.Headers.Authorization.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(authHeader) ||
                !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "unauthorized", "MCP endpoint zahtijeva Bearer token.");
                return;
            }

            var rawToken = authHeader["Bearer ".Length..].Trim();
            var connService = context.RequestServices.GetRequiredService<Sidro.Mcp.AiConnectionService>();
            var authResult = await connService.AuthenticateAsync(rawToken, context.RequestAborted);

            if (authResult.IsRateLimited)
            {
                await WriteErrorAsync(context, StatusCodes.Status429TooManyRequests,
                    authResult.ErrorCode ?? "rate_limited",
                    authResult.ErrorMessage ?? "Prekoračeno ograničenje broja poziva.");
                return;
            }

            if (authResult.Connection == null)
            {
                await WriteErrorAsync(context, StatusCodes.Status401Unauthorized,
                    authResult.ErrorCode ?? "unauthorized",
                    authResult.ErrorMessage ?? "Nevažeći MCP token.");
                return;
            }

            context.Items[Sidro.Mcp.McpContextKeys.Connection] = authResult.Connection;
            context.Items[ActorItemKey] = $"mcp:{authResult.Connection.ConnectionId}";
            await _next(context);
            return;
        }

        // 2. X-Sidro-Client guard on mutating requests (blocks simple cross-site HTML forms)
        if (MutatingMethods.Contains(context.Request.Method))
        {
            var clientHeader = context.Request.Headers["X-Sidro-Client"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(clientHeader))
            {
                // Still require auth first so unauthenticated probes get 401 per AC-16
                var probeActor = TryAuthenticate(context);
                if (probeActor == null)
                {
                    await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "unauthorized", "Potrebna je autentifikacija.");
                    return;
                }

                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "missing_client_header", "Nedostaje X-Sidro-Client zaglavlje.");
                return;
            }
        }

        // 3. Exchange endpoint validates the one-time code itself (returns 401 if missing/invalid)
        if (string.Equals(path, "/api/auth/exchange", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        // 4. Authenticate via Bearer token OR HttpOnly session cookie
        var actor = TryAuthenticate(context);
        if (actor == null)
        {
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "unauthorized", "Potrebna je autentifikacija.");
            return;
        }

        context.Items[ActorItemKey] = actor;
        await _next(context);
    }

    private string? TryAuthenticate(HttpContext context)
    {
        var authHeader = context.Request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(authHeader) &&
            authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authHeader["Bearer ".Length..];
            var actor = _auth.AuthenticateBearer(token);
            if (actor != null) return actor;
        }

        if (context.Request.Cookies.TryGetValue(SidroAuthService.SessionCookieName, out var cookieVal))
        {
            var actor = _auth.AuthenticateSessionCookie(cookieVal);
            if (actor != null) return actor;
        }

        return null;
    }

    public static async Task WriteErrorAsync(HttpContext context, int statusCode, string code, string message)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        var json = JsonSerializer.Serialize(new { code, message });
        await context.Response.WriteAsync(json);
    }
}
