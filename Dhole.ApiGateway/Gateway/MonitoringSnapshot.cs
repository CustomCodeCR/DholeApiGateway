using System.Security.Claims;
using System.Text.Json;

namespace Dhole.ApiGateway.Gateway;

public static class MonitoringSnapshot
{
    public const string StatusView = "dhole.gateway.monitoring.status.view";
    public const string SubscriptionView = "dhole.gateway.monitoring.subscriptions.view";
    public const string SubscriptionEdit = "dhole.gateway.monitoring.subscriptions.edit";

    public static bool CanRead(ClaimsPrincipal principal) => CanAccess(principal, StatusView);

    public static bool CanAccess(ClaimsPrincipal principal, string requiredScope)
    {
        if (principal.Identity?.IsAuthenticated != true) return false;
        if (requiredScope is not (StatusView or SubscriptionView or SubscriptionEdit)) return false;
        return principal.Claims.Where(c => c.Type is "scope" or "scp" or "scopes")
            .SelectMany(c => c.Value.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Contains(requiredScope, StringComparer.OrdinalIgnoreCase);
    }

    public static async Task<string?> ReadAsync(string path, string environment, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            // Never return arbitrarily large, stale, invalid or cross-environment observer data.
            await using var stream = File.OpenRead(path);
            const int maxBytes = 256 * 1024;
            if (stream.Length > maxBytes) return null;
            using var reader = new StreamReader(stream);
            var raw = await reader.ReadToEndAsync(ct);
            if (raw.Length > maxBytes) return null;
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("schemaVersion", out var schema) || schema.GetInt32() != 1 ||
                !root.TryGetProperty("environment", out var env) || env.GetString() != environment ||
                !root.TryGetProperty("checkedAt", out var timestamp) || !timestamp.TryGetDateTimeOffset(out var checkedAt) ||
                now - checkedAt > TimeSpan.FromSeconds(120) || checkedAt - now > TimeSpan.FromSeconds(10) ||
                !root.TryGetProperty("checks", out var checks) || checks.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("incidents", out var incidents) || incidents.ValueKind != JsonValueKind.Array)
                return null;
            return raw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
