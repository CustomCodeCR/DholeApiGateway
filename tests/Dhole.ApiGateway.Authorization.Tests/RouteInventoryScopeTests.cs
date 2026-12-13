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
    [InlineData("crm", "dhole.crm.internal.third-party-route-catalog.view")]
    [InlineData("CRM", "dhole.crm.internal.third-party-route-catalog.view")]
    [InlineData("operations", "dhole.operations.internal.third-party-route-catalog.view")]
    [InlineData("OPERATIONS", "dhole.operations.internal.third-party-route-catalog.view")]
    [InlineData("reports", "dhole.reports.internal.third-party-route-catalog.view")]
    [InlineData("REPORTS", "dhole.reports.internal.third-party-route-catalog.view")]
    [InlineData("storage", "dhole.storage.internal.third-party-route-catalog.view")]
    [InlineData("STORAGE", "dhole.storage.internal.third-party-route-catalog.view")]
    [InlineData("notifications", "dhole.notifications.internal.third-party-route-catalog.view")]
    [InlineData("NOTIFICATIONS", "dhole.notifications.internal.third-party-route-catalog.view")]
    [InlineData("auditlogs", "dhole.auditlogs.internal.third-party-route-catalog.view")]
    [InlineData("AUDITLOGS", "dhole.auditlogs.internal.third-party-route-catalog.view")]
    [InlineData("content", "dhole.content.internal.third-party-route-catalog.view")]
    [InlineData("CONTENT", "dhole.content.internal.third-party-route-catalog.view")]
    [InlineData("data-extraction", "dhole.data-extraction.internal.third-party-route-catalog.view")]
    [InlineData("DATA-EXTRACTION", "dhole.data-extraction.internal.third-party-route-catalog.view")]
    [InlineData("ai", "dhole.ai.internal.third-party-route-catalog.view")]
    [InlineData("AI", "dhole.ai.internal.third-party-route-catalog.view")]
    [InlineData("agents", "dhole.agent.internal.third-party-route-catalog.view")]
    [InlineData("AGENTS", "dhole.agent.internal.third-party-route-catalog.view")]
    [InlineData("agent", "integrations.thirdparty.manage")]
    [InlineData("dynamics-connector", "dhole.dynamics.internal.third-party-route-catalog.view")]
    [InlineData("dynamics-admin", "dhole.dynamics.internal.third-party-route-catalog.view")]
    [InlineData("DYNAMICS-ADMIN", "dhole.dynamics.internal.third-party-route-catalog.view")]
    [InlineData("dynamics", "integrations.thirdparty.manage")]
    public void IssuesOnlyTargetInventoryCapability(string service, string expected) =>
        Assert.Equal(expected, ThirdPartyRouteDiscovery.InventoryScope(service));
}
