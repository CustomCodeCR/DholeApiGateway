using System.Security.Claims;

namespace Dhole.ApiGateway.Gateway;

// Authorize only these explicit REST operations at the edge. Hub tickets are
// redeemed by their owner; do not consume or require a second JWT on upgrades.
public static class GatewayRealtimeAuthorization
{
    public const string TicketCreate = "dhole.gateway.operations.realtime-ticket.create";
    public const string EventsView = "dhole.gateway.operations.realtime-events.view";

    public static bool MatchesPrefix(PathString path, string prefix)
    {
        // A configured trailing slash (webhook ingress) must remain mandatory.
        if (prefix.EndsWith('/'))
            return (path.Value ?? "").StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        return path.StartsWithSegments(new PathString(prefix), StringComparison.OrdinalIgnoreCase);
    }

    public static string? RequiredScope(string method, string forwardedPath)
    {
        var path = forwardedPath.TrimEnd('/');
        if (HttpMethods.IsPost(method) && path.Equals("/api/operations/realtime/ticket", StringComparison.OrdinalIgnoreCase)) return TicketCreate;
        if (HttpMethods.IsGet(method) && path.Equals("/api/operations/realtime/events", StringComparison.OrdinalIgnoreCase)) return EventsView;
        return null;
    }

    public static bool HasScope(ClaimsPrincipal principal, string required) =>
        principal.Identity?.IsAuthenticated == true && (required is TicketCreate or EventsView) &&
        principal.Claims.Where(c => c.Type is "scope" or "scp" or "scopes")
            .SelectMany(c => c.Value.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Contains(required, StringComparer.OrdinalIgnoreCase);
}
