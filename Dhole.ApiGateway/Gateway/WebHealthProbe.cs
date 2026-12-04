using System.Text.Json;
using System.Text.RegularExpressions;

namespace Dhole.ApiGateway.Gateway;

public static class WebHealthProbe
{
    public static async Task<string?> ReadVersionAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentType?.MediaType != "application/json" || content.Headers.ContentLength > 4096)
            return null;
        var bytes = new byte[4097];
        await using var stream = await content.ReadAsStreamAsync(ct);
        var length = await stream.ReadAtLeastAsync(bytes.AsMemory(), bytes.Length, throwIfEndOfStream: false, cancellationToken: ct);
        if (length > 4096) return null;
        try
        {
            using var document = JsonDocument.Parse(bytes.AsMemory(0, length));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.String)
                return null;
            var value = version.GetString();
            return value is not null && Regex.IsMatch(value, @"\A\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?\z") ? value : null;
        }
        catch (JsonException) { return null; }
    }
}
