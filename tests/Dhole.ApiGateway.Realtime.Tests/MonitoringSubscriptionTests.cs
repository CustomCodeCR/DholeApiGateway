using System.Security.Claims;
using Dhole.ApiGateway.Gateway;
using Xunit;

namespace Dhole.ApiGateway.Realtime.Tests;

public sealed class MonitoringSubscriptionTests
{
    [Fact]
    public void SubscriptionIsBoundToAuthenticatedIdentityAndEnvironment()
    {
        var id = Guid.NewGuid().ToString("D");
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", id)], "jwt"));
        Assert.Equal(id, MonitoringSubscriptions.UserId(principal));
        Assert.Null(MonitoringSubscriptions.UserId(new ClaimsPrincipal()));
        Assert.NotEqual(MonitoringSubscriptions.KeyFor("dhole"), MonitoringSubscriptions.KeyFor("dhole-staging"));
        Assert.Throws<InvalidOperationException>(() => MonitoringSubscriptions.KeyFor("other"));
    }
}
