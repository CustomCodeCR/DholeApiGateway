using Dhole.ApiGateway.Gateway;
using Microsoft.AspNetCore.Http;
using System.Security.Claims;
using Xunit;

namespace Dhole.ApiGateway.Realtime.Tests;

public sealed class SystemAccessMiddlewareTests
{
    [Theory]
    [InlineData("/api/courier/miami-lockers", "courier")]
    [InlineData("/api/pricing/rates", "erp")]
    [InlineData("/api/auth/users", "erp")]
    [InlineData("/api/cloud/files", "cloud")]
    [InlineData("/api/x4/data", "x4")]
    [InlineData("/api/auth/change-password", null)]
    [InlineData("/api/auth/system-access/erp", null)]
    [InlineData("/api/auth/impersonation/stop", null)]
    [InlineData("/api/courier-test", null)]
    public void DestinationIsDerivedFromRoute(string path, string? expected)
        => Assert.Equal(expected, SystemAccessMiddleware.RequiredSystem(new PathString(path)));

    [Fact]
    public void OnlyAuthenticatedSessionClaimsEnableUserCheck()
    {
        Assert.False(SystemAccessMiddleware.IsUserSession(new ClaimsPrincipal(new ClaimsIdentity())));
        Assert.True(SystemAccessMiddleware.IsUserSession(new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim("session_id", Guid.NewGuid().ToString()) }, "jwt"))));
    }
}
