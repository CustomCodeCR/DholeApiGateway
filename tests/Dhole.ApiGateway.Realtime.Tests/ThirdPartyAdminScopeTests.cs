using System.Reflection;
using System.Security.Claims;
using Dhole.ApiGateway.ThirdParty;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Dhole.ApiGateway.Realtime.Tests;

public sealed class ThirdPartyAdminScopeTests
{
    [Fact]
    public void EachAdministrativeScopeIsIndependent()
    {
        string[] scopes = [
            "dhole.gateway.third-party.status.view",
            "dhole.gateway.third-party.catalog.view",
            "dhole.gateway.third-party.services.view",
            "dhole.gateway.third-party.routes.discover",
            "dhole.gateway.third-party.routes.resolve",
            "dhole.gateway.third-party.endpoints.view",
            "dhole.gateway.third-party.endpoints.create",
            "dhole.gateway.third-party.endpoints.edit",
            "dhole.gateway.third-party.endpoint-keys.view",
            "dhole.gateway.third-party.endpoint-keys.create",
            "dhole.gateway.third-party.keys.view",
            "dhole.gateway.third-party.keys.create",
            "dhole.gateway.third-party.keys.assign-endpoints",
            "dhole.gateway.third-party.keys.revoke",
            "dhole.gateway.third-party.preview.execute",
        ];
        var authorize = typeof(ThirdPartyApiEndpoints).GetMethod("Authorized", BindingFlags.NonPublic | BindingFlags.Static)!;
        bool Allowed(ClaimsPrincipal principal, string required) => (bool)authorize.Invoke(null, [new DefaultHttpContext { User = principal }, required])!;
        foreach (var required in scopes)
        {
            Assert.False(Allowed(new ClaimsPrincipal(), required));
            Assert.False(Allowed(new ClaimsPrincipal(new ClaimsIdentity([new Claim("scope", "integrations.thirdparty.manage")], "jwt")), required));
            foreach (var granted in scopes)
                Assert.Equal(granted == required, Allowed(new ClaimsPrincipal(new ClaimsIdentity([new Claim("scope", granted)], "jwt")), required));
        }
    }
}
