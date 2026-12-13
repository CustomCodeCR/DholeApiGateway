using System.Security.Claims;
using Dhole.ApiGateway.Gateway;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Dhole.ApiGateway.Authorization.Tests;

public sealed class RealtimeProxyScopeTests
{
    [Theory]
    [InlineData("POST", "/api/operations/realtime/ticket", GatewayRealtimeAuthorization.TicketCreate)]
    [InlineData("GET", "/api/operations/realtime/events/", GatewayRealtimeAuthorization.EventsView)]
    [InlineData("POST", "/API/OPERATIONS/REALTIME/TICKET/", GatewayRealtimeAuthorization.TicketCreate)]
    [InlineData("GET", "/hubs/operations", null)]
    [InlineData("POST", "/api/notifications/hub/ticket", null)]
    [InlineData("POST", "/api/notifications/hub/negotiate", null)]
    [InlineData("POST", "/api/operations/realtime/events", null)]
    [InlineData("POST", "/api/operations/realtime/ticket-other", null)]
    public void RestRoutesAreIndependent(string method, string path, string? expected) =>
        Assert.Equal(expected, GatewayRealtimeAuthorization.RequiredScope(method, path));

    [Theory]
    [InlineData(GatewayRealtimeAuthorization.TicketCreate, GatewayRealtimeAuthorization.EventsView)]
    [InlineData(GatewayRealtimeAuthorization.EventsView, GatewayRealtimeAuthorization.TicketCreate)]
    public void NoLegacyOrCrossScopeAuthorization(string required, string other)
    {
        ClaimsPrincipal User(params Claim[] claims) => new(new ClaimsIdentity(claims, "jwt"));
        Assert.False(GatewayRealtimeAuthorization.HasScope(new ClaimsPrincipal(), required));
        Assert.False(GatewayRealtimeAuthorization.HasScope(User(new Claim("scope", "operations.case.read operations.realtime.read"), new Claim(ClaimTypes.Role, "Administrador")), required));
        Assert.False(GatewayRealtimeAuthorization.HasScope(User(new Claim("scp", other)), required));
        Assert.True(GatewayRealtimeAuthorization.HasScope(User(new Claim("scp", required)), required));
    }

    [Theory]
    [InlineData("/api/operations", "/api/operations", true)]
    [InlineData("/api/operations/realtime/ticket", "/api/operations", true)]
    [InlineData("/api/operations-other", "/api/operations", false)]
    [InlineData("/api/webhooks/oauth/token", "/api/webhooks/", true)]
    [InlineData("/api/webhooks", "/api/webhooks/", false)]
    public void RoutePrefixHasSegmentBoundary(string path, string prefix, bool expected) =>
        Assert.Equal(expected, GatewayRealtimeAuthorization.MatchesPrefix(new PathString(path), prefix));
}
