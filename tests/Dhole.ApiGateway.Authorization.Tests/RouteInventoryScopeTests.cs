using Dhole.ApiGateway.ThirdParty;
using Xunit;

namespace Dhole.ApiGateway.Authorization.Tests;

public sealed class RouteInventoryScopeTests
{
    [Theory]
    [InlineData("auth", "dhole.auth.internal.third-party-route-catalog.view")]
    [InlineData("AUTH", "dhole.auth.internal.third-party-route-catalog.view")]
    [InlineData("config", "dhole.config.internal.third-party-route-catalog.view")]
    [InlineData("CONFIG", "dhole.config.internal.third-party-route-catalog.view")]
    [InlineData("pricing", "dhole.pricing.internal.third-party-route-catalog.view")]
    [InlineData("PRICING", "dhole.pricing.internal.third-party-route-catalog.view")]
    [InlineData("crm", "integrations.thirdparty.manage")]
    public void IssuesOnlyTargetInventoryCapability(string service, string expected) =>
        Assert.Equal(expected, ThirdPartyRouteDiscovery.InventoryScope(service));
}
