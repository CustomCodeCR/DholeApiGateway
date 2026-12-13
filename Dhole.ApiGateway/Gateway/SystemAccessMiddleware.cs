using System.Net;
using System.Security.Claims;
using Microsoft.Extensions.Options;

namespace Dhole.ApiGateway.Gateway;

// Do not trust Origin, app headers or caller-supplied grants. The authoritative
// check uses the existing bearer token delegated to Auth for the destination.
public sealed class SystemAccessMiddleware(RequestDelegate next,
    IHttpClientFactory clients, IOptions<GatewayOptions> options, ILogger<SystemAccessMiddleware> logger)
{
    private static readonly string[] ErpPrefixes =
    [
        "/api/auth/users", "/api/auth/roles", "/api/auth/scopes", "/api/auth/sessions",
        "/api/auth/impersonation", "/api/pricing", "/api/crm", "/api/operations",
        "/hubs/operations", "/api/analytics", "/api/reports", "/api/auditlogs",
        "/api/data-extraction", "/api/ai", "/api/agents", "/api/dynamics-connector",
        "/api/dynamics-admin", "/api/content", "/api/integrations", "/api/monitoring",
        "/api/config/srm", "/api/notifications/messages"
    ];

    public static string? RequiredSystem(PathString path)
    {
        if (path.StartsWithSegments("/api/courier")) return "courier";
        if (path.StartsWithSegments("/api/cloud")) return "cloud";
        if (path.StartsWithSegments("/api/x4")) return "x4";
        // Stop impersonation must remain accessible even after a grant changes.
        if (path.Equals(new PathString("/api/auth/impersonation/stop"))) return null;
        return ErpPrefixes.Any(p => path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase)) ? "erp" : null;
    }

    public static bool IsUserSession(ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true &&
        (user.HasClaim(c => c.Type == "dhole_systems") ||
         user.HasClaim(c => c.Type is "session_id" or "sessionId" or "sid" or
             "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/sid"));

    public async Task InvokeAsync(HttpContext context)
    {
        var system = RequiredSystem(context.Request.Path);
        if (system is null || HttpMethods.IsOptions(context.Request.Method) || !IsUserSession(context.User))
        {
            // Public webhooks and service/API-key traffic keep their existing downstream authorization.
            await next(context);
            return;
        }

        var auth = options.Value.Routes.FirstOrDefault(r =>
            string.Equals(r.Prefix, "/api/auth", StringComparison.OrdinalIgnoreCase));
        if (auth is null)
        {
            await Deny(context, 503, "Gateway.SystemAccessUnavailable");
            return;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var path = auth.StripPrefix ? "/system-access/" : "/api/auth/system-access/";
            using var request = new HttpRequestMessage(HttpMethod.Get, auth.Destination.TrimEnd('/') + path + system);
            request.Headers.TryAddWithoutValidation("Authorization", context.Request.Headers.Authorization.ToString());
            using var response = await clients.CreateClient("gateway").SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                await next(context);
                return;
            }
            logger.LogWarning("Delegated system access for {System} returned HTTP {StatusCode}; trace {TraceId}", system, (int)response.StatusCode, context.TraceIdentifier);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                await Deny(context, 401, "Auth.SessionInvalid");
            else if (response.StatusCode == HttpStatusCode.Forbidden)
                await Deny(context, 403, "Auth.SystemAccessDenied");
            else
                await Deny(context, 503, "Gateway.SystemAccessUnavailable");
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException && !context.RequestAborted.IsCancellationRequested)
        {
            logger.LogWarning("System access check unavailable for {System}", system);
            if (!context.Response.HasStarted) await Deny(context, 503, "Gateway.SystemAccessUnavailable");
        }
    }

    private static async Task Deny(HttpContext context, int status, string code)
    {
        context.Response.StatusCode = status;
        var message = status switch
        {
            401 => "La sesión no es válida o expiró.",
            403 => "No tiene acceso al sistema solicitado.",
            _ => "No fue posible verificar el acceso al sistema con Auth. Intente nuevamente o contacte a soporte."
        };
        await context.Response.WriteAsJsonAsync(new { code, message, traceId = context.TraceIdentifier });
    }
}
