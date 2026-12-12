using System.Security.Claims;
using System.Text.Json;
using Dhole.ApiGateway.Gateway;
using Xunit;

namespace Dhole.ApiGateway.Realtime.Tests;

public sealed class MonitoringSnapshotTests
{
    [Fact]
    public void MonitoringActionsRequireDistinctExplicitScopes()
    {
        static ClaimsPrincipal WithScope(string scope) => new(new ClaimsIdentity([new Claim("scope", scope)], "jwt"));
        Assert.False(MonitoringSnapshot.CanRead(new ClaimsPrincipal()));
        Assert.False(MonitoringSnapshot.CanRead(WithScope("monitoring.services.view")));
        Assert.False(MonitoringSnapshot.CanRead(WithScope("pricing.rates.view")));
        Assert.False(MonitoringSnapshot.CanRead(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "SuperAdmin")], "jwt"))));
        string[] actions = [MonitoringSnapshot.StatusView, MonitoringSnapshot.SubscriptionView, MonitoringSnapshot.SubscriptionEdit];
        foreach (var granted in actions)
            foreach (var required in actions)
                Assert.Equal(granted == required, MonitoringSnapshot.CanAccess(WithScope(granted), required));
        Assert.False(MonitoringSnapshot.CanAccess(WithScope("arbitrary"), "arbitrary"));
        Assert.True(MonitoringSnapshot.CanRead(WithScope("pricing.rates.view " + MonitoringSnapshot.StatusView)));
    }

    [Fact]
    public async Task SnapshotMustBeFreshAndEnvironmentBound()
    {
        var path = Path.GetTempFileName();
        var now = DateTimeOffset.UtcNow;
        try
        {
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new {
                schemaVersion = 1, environment = "dhole-staging", checkedAt = now,
                checks = new Dictionary<string,object>(), incidents = Array.Empty<object>()
            }));
            Assert.NotNull(await MonitoringSnapshot.ReadAsync(path, "dhole-staging", now, CancellationToken.None));
            Assert.Null(await MonitoringSnapshot.ReadAsync(path, "dhole", now, CancellationToken.None));
            Assert.Null(await MonitoringSnapshot.ReadAsync(path, "dhole-staging", now.AddMinutes(3), CancellationToken.None));
            await File.WriteAllTextAsync(path, "not json");
            Assert.Null(await MonitoringSnapshot.ReadAsync(path, "dhole-staging", now, CancellationToken.None));
        }
        finally { File.Delete(path); }
    }
}
