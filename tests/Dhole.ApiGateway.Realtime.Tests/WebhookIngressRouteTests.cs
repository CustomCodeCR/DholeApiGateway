using Xunit;
using Dhole.ApiGateway.Gateway;
using Microsoft.AspNetCore.Http;
namespace Dhole.ApiGateway.Realtime.Tests;
public sealed class WebhookIngressRouteTests
{
    [Theory]
    [InlineData("/api/webhooks/oauth/token")]
    [InlineData("/api/webhooks/maersk/booking-status")]
    public void Webhook_ingress_uses_downstream_provider_authorization(string path)
    {
        Assert.Null(SystemAccessMiddleware.RequiredSystem(new PathString(path)));
    }
    [Fact]
    public void Management_remains_erp_scoped()
    {
        Assert.Equal("erp",SystemAccessMiddleware.RequiredSystem(new PathString("/api/integrations/webhooks/subscriptions")));
    }
}
