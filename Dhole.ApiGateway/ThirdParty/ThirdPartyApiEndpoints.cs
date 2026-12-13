using System.Net;
using CustomCodeFramework.Auth.Abstractions;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dhole.ApiGateway.Gateway;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Dhole.ApiGateway.ThirdParty;

// A published contract never contains credentials or a free-form upstream URL.
// Targets are explicitly approved in ThirdParty:Targets configuration.
public sealed record PublishedField(string Public, string Internal, bool Required = false);
public sealed record PublishedEndpoint(
    Guid Id, string Name, string Slug, string Target,
    List<PublishedField> Inputs, List<PublishedField> Outputs,
    string? ResponseRoot, bool Enabled, Dictionary<string, JsonElement>? Defaults = null);
public sealed record ApprovedTarget(string Code, string Service, string Method, string Path, string Description)
{
    // Only indicates whether an internal service credential was configured;
    // does not attest to its validity or to tenant-level authorization.
    public string? CatalogSlug { get; init; }
    public bool Ready { get; init; }
    public IReadOnlyList<ThirdPartyFieldOption> InputFields { get; init; } = [];
    public IReadOnlyList<ThirdPartyFieldOption> OutputFields { get; init; } = [];
    public IReadOnlyDictionary<string, IReadOnlyList<ThirdPartyFieldOption>> NestedInputFields { get; init; }
        = new Dictionary<string, IReadOnlyList<ThirdPartyFieldOption>>();
}
public sealed record IssueKeyRequest(string Label, int ExpiresInDays = 90, int MaxRequestsPerMinute = 30);
public sealed record KeyEndpointLinksRequest(Guid[] EndpointIds);
public sealed record PreviewRequest(PublishedEndpoint Endpoint, Dictionary<string, JsonElement>? Parameters, string? Id);

// Exposes readiness without leaking connection strings, tokens or database details.
public sealed class ThirdPartyModuleReadiness
{
    public bool StorageReady { get; set; }
    public string Message { get; set; } = "Almacenamiento de integraciones pendiente.";
}

public static class ThirdPartyApiEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex Slug = new("^[a-z][a-z0-9-]{2,63}$", RegexOptions.Compiled);
    private static readonly Regex Field = new("^[a-zA-Z][a-zA-Z0-9_]{0,79}$", RegexOptions.Compiled);
    private static readonly Regex Source = new("^[a-zA-Z][a-zA-Z0-9_.]{0,159}$", RegexOptions.Compiled);
    private static readonly Regex Identifier = new("^[a-zA-Z0-9_.-]{1,128}$", RegexOptions.Compiled);
    private static readonly string[] SupportedMethods = ["GET", "POST", "PUT", "PATCH", "DELETE"];
    private static readonly HashSet<string> PublicServices = new(StringComparer.OrdinalIgnoreCase)
        { "pricing", "crm", "config", "reports", "srm", "operations" };

    public static async Task MigrateStorageAsync(IServiceProvider services, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ThirdPartyDbContext>();
        // EF may attempt to create its __EFMigrationsHistory table inside
        // the model's default 'integrations' schema BEFORE applying the first
        // migration's EnsureSchema(). That produces SQLSTATE 3F000 on a fresh DB.
        // Prepare the database/schema idempotently, then let EF own all tables.
        // Never use EnsureCreated() or reset existing migration history.
        var creator = db.GetService<IRelationalDatabaseCreator>();
        if (!await creator.ExistsAsync(ct))
            await creator.CreateAsync(ct);
        await db.Database.ExecuteSqlRawAsync(
            "CREATE SCHEMA IF NOT EXISTS integrations;", ct);
        await db.Database.MigrateAsync(ct);
    }

    public static void MapThirdPartyEndpoints(this WebApplication app)
    {
        var admin = app.MapGroup("/api/integrations/third-party").RequireAuthorization();

        admin.MapGet("/status", (HttpContext ctx, ThirdPartyModuleReadiness status) =>
            Authorized(ctx, "dhole.gateway.third-party.status.view")
                ? Results.Ok(new { routesRegistered = true, storageReady = status.StorageReady, message = status.Message })
                : Results.Forbid());

        admin.MapGet("/catalog", (HttpContext ctx, IConfiguration cfg) =>
            Authorized(ctx, "dhole.gateway.third-party.catalog.view") ? Results.Ok(Targets(cfg)) : Results.Forbid());

        // Read-only inventory: all registered Gateway service prefixes, not only Pricing/Config.
        admin.MapGet("/services", (HttpContext ctx, IOptions<GatewayOptions> gateway) =>
            Authorized(ctx, "dhole.gateway.third-party.services.view") ? Results.Ok(ThirdPartyRouteDiscovery.Services(gateway.Value)) : Results.Forbid());

        admin.MapGet("/discover/{service}", async (HttpContext ctx, string service, IConfiguration cfg,
            IOptions<GatewayOptions> gateway, IHttpClientFactory clients, ITokenService issuer) =>
        {
            if (!Authorized(ctx, "dhole.gateway.third-party.routes.discover")) return Results.Forbid();
            // Use a fresh, narrowly-scoped machine identity for this metadata-only
            // operation. Never forward the administrator's user session downstream.
            var catalogToken = issuer.CreateToken(new TokenRequest
            {
                UserId = "31b0f3f4-9187-4667-b85c-b871ce6399ab",
                UserName = "dhole-route-discovery",
                UserType = "service",
                Scopes = [ThirdPartyRouteDiscovery.InventoryScope(service)],
                ExtraClaims = new Dictionary<string, string>
                {
                    ["integration_source"] = "dhole-route-discovery",
                    ["integration_target"] = service.ToLowerInvariant(),
                },
            });
            return Results.Ok(await ThirdPartyRouteDiscovery.DiscoverAsync(
                service, cfg, gateway.Value, clients, "Bearer " + catalogToken, ctx.RequestAborted));
        });

        admin.MapPost("/resolve", (HttpContext ctx, IConfiguration cfg, IOptions<GatewayOptions> gateway,
            RouteSelectionRequest selection) =>
        {
            if (!Authorized(ctx, "dhole.gateway.third-party.routes.resolve")) return Results.Forbid();
            var target = ThirdPartyRouteDiscovery.Resolve(selection, cfg, gateway.Value);
            return target is null
                ? Results.BadRequest(new { message = "Ruta no válida o servicio sin conexión registrada en Gateway." })
                : Results.Ok(target);
        });

        admin.MapGet("/endpoints", async (HttpContext ctx, IConfiguration cfg) =>
        {
            if (!Authorized(ctx, "dhole.gateway.third-party.endpoints.view")) return Results.Forbid();
            await using var db = await Open(cfg, ctx.RequestAborted);
            await using var cmd = new NpgsqlCommand(
                "select document::text from integrations.public_endpoints order by slug", db);
            await using var reader = await cmd.ExecuteReaderAsync(ctx.RequestAborted);
            var definitions = new List<PublishedEndpoint>();
            while (await reader.ReadAsync(ctx.RequestAborted))
                definitions.Add(JsonSerializer.Deserialize<PublishedEndpoint>(reader.GetString(0), Json)!);
            return Results.Ok(definitions);
        });

        admin.MapPost("/endpoints", async (HttpContext ctx, IConfiguration cfg, IOptions<GatewayOptions> gateway, PublishedEndpoint input) =>
        {
            if (!Authorized(ctx, "dhole.gateway.third-party.endpoints.create")) return Results.Forbid();
            var definition = input with { Id = Guid.NewGuid(), Enabled = false };
            var error = Validate(definition, cfg, gateway.Value);
            if (error is not null) return Results.BadRequest(new { message = error });
            await using var db = await Open(cfg, ctx.RequestAborted);
            await using var cmd = new NpgsqlCommand(
                "insert into integrations.public_endpoints(id,slug,document,enabled) values (@id,@slug,@doc,false)", db);
            AddDefinitionParams(cmd, definition);
            await cmd.ExecuteNonQueryAsync(ctx.RequestAborted);
            return Results.Created("/api/integrations/third-party/endpoints/" + definition.Id, definition);
        });

        admin.MapPut("/endpoints/{id:guid}", async (HttpContext ctx, IConfiguration cfg, IOptions<GatewayOptions> gateway, Guid id, PublishedEndpoint input) =>
        {
            if (!Authorized(ctx, "dhole.gateway.third-party.endpoints.edit")) return Results.Forbid();
            var definition = input with { Id = id };
            var error = Validate(definition, cfg, gateway.Value);
            if (error is not null) return Results.BadRequest(new { message = error });
            await using var db = await Open(cfg, ctx.RequestAborted);
            // A changed contract must not silently add new authority to a previously issued key.
            // Unlink only this API, retaining the key and access to its other linked APIs.
            await using var tx = await db.BeginTransactionAsync(ctx.RequestAborted);
            string? previousDocument;
            await using (var before = new NpgsqlCommand(
                "select document::text from integrations.public_endpoints where id=@id for update", db, tx))
            {
                before.Parameters.AddWithValue("id", id);
                previousDocument = (string?)await before.ExecuteScalarAsync(ctx.RequestAborted);
            }
            if (previousDocument is null) return Results.NotFound();
            var previous = JsonSerializer.Deserialize<PublishedEndpoint>(previousDocument, Json)!;
            var contractChanged =
                JsonSerializer.Serialize(previous with { Enabled = false }, Json) !=
                JsonSerializer.Serialize(definition with { Enabled = false }, Json);
            await using var cmd = new NpgsqlCommand(
                "update integrations.public_endpoints set slug=@slug,document=@doc,enabled=@enabled,updated_at=now() where id=@id", db, tx);
            AddDefinitionParams(cmd, definition);
            cmd.Parameters.AddWithValue("enabled", definition.Enabled);
            if (await cmd.ExecuteNonQueryAsync(ctx.RequestAborted) == 0)
                return Results.NotFound();
            if (contractChanged)
            {
                await using var unlink = new NpgsqlCommand(
                    "delete from integrations.public_key_endpoints where endpoint_id=@id", db, tx);
                unlink.Parameters.AddWithValue("id", id);
                await unlink.ExecuteNonQueryAsync(ctx.RequestAborted);
            }
            await tx.CommitAsync(ctx.RequestAborted);
            return Results.Ok(definition);
        });

        admin.MapGet("/endpoints/{id:guid}/keys", async (HttpContext ctx, IConfiguration cfg, Guid id) =>
        {
            if (!Authorized(ctx, "dhole.gateway.third-party.endpoint-keys.view")) return Results.Forbid();
            await using var db = await Open(cfg, ctx.RequestAborted);
            await using var cmd = new NpgsqlCommand(
                "select k.id,k.label,k.prefix,k.active,k.expires_at,k.max_per_minute,k.created_at,k.last_used_at from integrations.public_keys k join integrations.public_key_endpoints l on l.key_id=k.id where l.endpoint_id=@id order by k.created_at desc", db);
            cmd.Parameters.AddWithValue("id", id);
            await using var r = await cmd.ExecuteReaderAsync(ctx.RequestAborted);
            var keys = new List<object>();
            while (await r.ReadAsync(ctx.RequestAborted))
                keys.Add(new {
                    id = r.GetGuid(0), label = r.GetString(1), prefix = r.GetString(2),
                    active = r.GetBoolean(3), expiresAt = r.GetDateTime(4), maxRequestsPerMinute = r.GetInt32(5),
                    createdAt = r.GetDateTime(6), lastUsedAt = r.IsDBNull(7) ? (DateTime?)null : r.GetDateTime(7)
                });
            return Results.Ok(keys);
        });

        admin.MapPost("/endpoints/{id:guid}/keys", async (HttpContext ctx, IConfiguration cfg, Guid id, IssueKeyRequest request) =>
        {
            if (!Authorized(ctx, "dhole.gateway.third-party.endpoint-keys.create")) return Results.Forbid();
            if (string.IsNullOrWhiteSpace(request.Label) || request.Label.Length > 100 ||
                request.ExpiresInDays is < 1 or > 365 || request.MaxRequestsPerMinute is < 1 or > 300)
                return Results.BadRequest(new { message = "Nombre, vencimiento o límite inválido." });
            await using var db = await Open(cfg, ctx.RequestAborted);
            await using (var check = new NpgsqlCommand("select enabled from integrations.public_endpoints where id=@id", db))
            {
                check.Parameters.AddWithValue("id", id);
                if (await check.ExecuteScalarAsync(ctx.RequestAborted) is not true)
                    return Results.BadRequest(new { message = "Publicá el endpoint antes de generar una clave." });
            }
            // Backward compatible legacy issuance: the same key is also registered in the link table.
            var secret = "dh_ext_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var keyId = Guid.NewGuid();
            await using var tx = await db.BeginTransactionAsync(ctx.RequestAborted);
            await using (var cmd = new NpgsqlCommand(
                "insert into integrations.public_keys(id,endpoint_id,label,prefix,secret_hash,expires_at,max_per_minute) values(@id,@ep,@label,@prefix,@hash,@expires,@limit)", db, tx))
            {
                cmd.Parameters.AddWithValue("id", keyId);
                cmd.Parameters.AddWithValue("ep", id);
                cmd.Parameters.AddWithValue("label", request.Label.Trim());
                cmd.Parameters.AddWithValue("prefix", secret[..15]);
                cmd.Parameters.AddWithValue("hash", Sha(secret));
                cmd.Parameters.AddWithValue("expires", DateTime.UtcNow.AddDays(request.ExpiresInDays));
                cmd.Parameters.AddWithValue("limit", request.MaxRequestsPerMinute);
                await cmd.ExecuteNonQueryAsync(ctx.RequestAborted);
            }
            await using (var link = new NpgsqlCommand(
                "insert into integrations.public_key_endpoints(key_id,endpoint_id) values(@key,@endpoint)", db, tx))
            {
                link.Parameters.AddWithValue("key", keyId);
                link.Parameters.AddWithValue("endpoint", id);
                await link.ExecuteNonQueryAsync(ctx.RequestAborted);
            }
            await tx.CommitAsync(ctx.RequestAborted);
            return Results.Ok(new { id = keyId, apiKey = secret }); // Display only once.
        });

        // Keys belong to the consuming application, not to an API route.
        admin.MapGet("/keys", async (HttpContext ctx, IConfiguration cfg) =>
        {
            if (!Authorized(ctx, "dhole.gateway.third-party.keys.view")) return Results.Forbid();
            await using var db = await Open(cfg, ctx.RequestAborted);
            await using var cmd = new NpgsqlCommand("""
                select k.id,k.label,k.prefix,k.active,k.expires_at,k.max_per_minute,
                       k.created_at,k.last_used_at,
                       coalesce((select array_agg(l.endpoint_id order by l.endpoint_id)
                           from integrations.public_key_endpoints l where l.key_id=k.id), ARRAY[]::uuid[])
                from integrations.public_keys k order by k.created_at desc
                """, db);
            await using var reader = await cmd.ExecuteReaderAsync(ctx.RequestAborted);
            var items = new List<object>();
            while (await reader.ReadAsync(ctx.RequestAborted))
                items.Add(new {
                    id = reader.GetGuid(0), label = reader.GetString(1), prefix = reader.GetString(2),
                    active = reader.GetBoolean(3), expiresAt = reader.GetDateTime(4),
                    maxRequestsPerMinute = reader.GetInt32(5), createdAt = reader.GetDateTime(6),
                    lastUsedAt = reader.IsDBNull(7) ? (DateTime?)null : reader.GetDateTime(7),
                    endpointIds = reader.GetFieldValue<Guid[]>(8)
                });
            return Results.Ok(items);
        });

        admin.MapPost("/keys", async (HttpContext ctx, IConfiguration cfg, IssueKeyRequest request) =>
        {
            if (!Authorized(ctx, "dhole.gateway.third-party.keys.create")) return Results.Forbid();
            if (string.IsNullOrWhiteSpace(request.Label) || request.Label.Length > 100 ||
                request.ExpiresInDays is < 1 or > 365 || request.MaxRequestsPerMinute is < 1 or > 300)
                return Results.BadRequest(new { message = "Nombre, vencimiento o cuota inválidos." });
            var secret = "dh_ext_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            var id = Guid.NewGuid();
            await using var db = await Open(cfg, ctx.RequestAborted);
            await using var cmd = new NpgsqlCommand("""
                insert into integrations.public_keys(id,endpoint_id,label,prefix,secret_hash,expires_at,max_per_minute)
                values (@id,NULL,@label,@prefix,@hash,@expires,@limit)
                """, db);
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("label", request.Label.Trim());
            cmd.Parameters.AddWithValue("prefix", secret[..15]);
            cmd.Parameters.AddWithValue("hash", Sha(secret));
            cmd.Parameters.AddWithValue("expires", DateTime.UtcNow.AddDays(request.ExpiresInDays));
            cmd.Parameters.AddWithValue("limit", request.MaxRequestsPerMinute);
            await cmd.ExecuteNonQueryAsync(ctx.RequestAborted);
            return Results.Ok(new { id, apiKey = secret });
        });

        admin.MapPut("/keys/{id:guid}/endpoints",
            async (HttpContext ctx, IConfiguration cfg, Guid id, KeyEndpointLinksRequest request) =>
        {
            if (!Authorized(ctx, "dhole.gateway.third-party.keys.assign-endpoints")) return Results.Forbid();
            if (request.EndpointIds is null || request.EndpointIds.Length > 100 ||
                request.EndpointIds.Distinct().Count() != request.EndpointIds.Length)
                return Results.BadRequest(new { message = "Seleccioná hasta 100 APIs distintas." });
            await using var db = await Open(cfg, ctx.RequestAborted);
            await using var tx = await db.BeginTransactionAsync(ctx.RequestAborted);
            await using (var checkKey = new NpgsqlCommand(
                "select 1 from integrations.public_keys where id=@id and active=true for update", db, tx))
            {
                checkKey.Parameters.AddWithValue("id", id);
                if (await checkKey.ExecuteScalarAsync(ctx.RequestAborted) is null)
                    return Results.NotFound();
            }
            if (request.EndpointIds.Length > 0)
            {
                await using var validate = new NpgsqlCommand(
                    "select count(*) from integrations.public_endpoints where id=any(@ids)", db, tx);
                validate.Parameters.AddWithValue("ids", request.EndpointIds);
                if ((long)(await validate.ExecuteScalarAsync(ctx.RequestAborted) ?? 0L) != request.EndpointIds.Length)
                    return Results.BadRequest(new { message = "Una o más APIs no existen." });
            }
            await using (var clear = new NpgsqlCommand(
                "delete from integrations.public_key_endpoints where key_id=@id", db, tx))
            {
                clear.Parameters.AddWithValue("id", id);
                await clear.ExecuteNonQueryAsync(ctx.RequestAborted);
            }
            if (request.EndpointIds.Length > 0)
            {
                await using var attach = new NpgsqlCommand(
                    "insert into integrations.public_key_endpoints(key_id,endpoint_id) select @id, unnest(@ids::uuid[])", db, tx);
                attach.Parameters.AddWithValue("id", id);
                attach.Parameters.AddWithValue("ids", request.EndpointIds);
                await attach.ExecuteNonQueryAsync(ctx.RequestAborted);
            }
            await tx.CommitAsync(ctx.RequestAborted);
            return Results.NoContent();
        });

        admin.MapDelete("/keys/{id:guid}", async (HttpContext ctx, IConfiguration cfg, Guid id) =>
        {
            if (!Authorized(ctx, "dhole.gateway.third-party.keys.revoke")) return Results.Forbid();
            await using var db = await Open(cfg, ctx.RequestAborted);
            await using var cmd = new NpgsqlCommand("update integrations.public_keys set active=false where id=@id", db);
            cmd.Parameters.AddWithValue("id", id);
            return await cmd.ExecuteNonQueryAsync(ctx.RequestAborted) == 0 ? Results.NotFound() : Results.NoContent();
        });

        // Private preview: GET only, with the administrator's own JWT and scopes.
        // No API Key, published endpoint, system identity, or mutation is required.
        admin.MapPost("/preview", async (HttpContext ctx, IConfiguration cfg,
            IOptions<GatewayOptions> gateway, IHttpClientFactory clients, PreviewRequest request) =>
        {
            if (!Authorized(ctx, "dhole.gateway.third-party.preview.execute")) return Results.Forbid();
            if (request.Endpoint is null)
                return Results.BadRequest(new { message = "Falta el contrato de la API." });
            var definition = request.Endpoint with { Enabled = false };
            var target = ResolveTarget(definition.Target, cfg, gateway.Value);
            if (target is null || target.Method != "GET")
                return Results.BadRequest(new { message = "La previsualización solo permite operaciones GET." });
            var invalid = Validate(definition, cfg, gateway.Value);
            if (invalid is not null) return Results.BadRequest(new { message = invalid });
            var registered = gateway.Value.Routes.FirstOrDefault(r =>
                r.Prefix.Equals("/api/" + target.Service, StringComparison.OrdinalIgnoreCase));
            if (registered is null || !Uri.TryCreate(registered.Destination, UriKind.Absolute, out var upstream) ||
                upstream.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(upstream.UserInfo))
                return Results.BadRequest(new { message = "El servicio de destino no está registrado." });
            var parameters = request.Parameters ?? new Dictionary<string, JsonElement>();
            if (parameters.Count > 100 || parameters.Keys.Any(k => !definition.Inputs.Any(f => f.Public == k)))
                return Results.BadRequest(new { message = "La prueba contiene parámetros no publicados." });
            var pathValues = new Dictionary<string, string>(StringComparer.Ordinal);
            var queries = new List<string>();
            var catalogFilters = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in definition.Inputs)
            {
                if (!parameters.TryGetValue(field.Public, out var node) ||
                    node.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                {
                    if (field.Required)
                        return Results.BadRequest(new { message = "Falta el parámetro " + field.Public });
                    continue;
                }
                var elements = node.ValueKind == JsonValueKind.Array
                    ? node.EnumerateArray().ToArray() : [node];
                if (elements.Length > 100) return Results.BadRequest(new { message = "Demasiados valores." });
                foreach (var element in elements)
                {
                    if (element.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or
                        JsonValueKind.True or JsonValueKind.False))
                        return Results.BadRequest(new { message = "Solo se aceptan parámetros GET simples." });
                    var value = element.ToString();
                    if (value.Length > 2048) return Results.BadRequest(new { message = "Parámetro demasiado largo." });
                    if (definition.Target.StartsWith("route.", StringComparison.Ordinal) &&
                        field.Internal.StartsWith("path.", StringComparison.Ordinal))
                    {
                        if (elements.Length != 1)
                            return Results.BadRequest(new { message = "El parámetro de ruta debe ser único." });
                        pathValues[field.Internal[5..]] = value;
                    }
                    else if (IsCatalogFilter(target, field))
                    {
                        if (elements.Length != 1)
                            return Results.BadRequest(new { message = "Solo se permite un valor por filtro de metadatos." });
                        catalogFilters[field.Internal["metadataJson.".Length..]] = value;
                    }
                    else
                    {
                        var name = definition.Target.StartsWith("route.", StringComparison.Ordinal) &&
                            field.Internal.StartsWith("query.", StringComparison.Ordinal)
                            ? field.Internal[6..] : field.Internal;
                        queries.Add(Uri.EscapeDataString(name) + "=" + Uri.EscapeDataString(value));
                    }
                }
            }
            string? suffix;
            if (definition.Target.StartsWith("route.", StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(request.Id))
                    return Results.BadRequest(new { message = "Usá los parámetros declarados de la ruta." });
                suffix = ThirdPartyRouteDiscovery.BuildPath(target.Path, pathValues);
            }
            else
            {
                var requestedId = request.Id?.Trim();
                var requiresId = target.Path.Contains("{id}", StringComparison.Ordinal);
                if (requiresId && (requestedId is null || !Identifier.IsMatch(requestedId)))
                    return Results.BadRequest(new { message = "Ingresá el identificador del registro." });
                if (!requiresId && !string.IsNullOrWhiteSpace(requestedId))
                    return Results.BadRequest(new { message = "La ruta no requiere identificador." });
                suffix = target.Path.Replace("{id}", Uri.EscapeDataString(requestedId ?? ""), StringComparison.Ordinal)
                    .Replace("{catalogGroupSlug}", Uri.EscapeDataString(target.CatalogSlug ?? ""), StringComparison.Ordinal);
            }
            if (suffix is null) return Results.BadRequest(new { message = "Faltan parámetros de ruta." });
            if (registered.StripPrefix) suffix = suffix[registered.Prefix.Length..];
            var destination = registered.Destination.TrimEnd('/') + suffix +
                (queries.Count > 0 ? "?" + string.Join("&", queries) : "");
            if (!Uri.TryCreate(destination, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https"))
                return Results.BadRequest(new { message = "Destino inválido." });

            var authorization = ctx.Request.Headers.Authorization.ToString();
            if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return Results.Unauthorized();
            using var outgoing = new HttpRequestMessage(HttpMethod.Get, uri);
            outgoing.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", authorization[7..].Trim());
            outgoing.Headers.TryAddWithoutValidation("X-Correlation-Id", ctx.TraceIdentifier);
            try
            {
                using var response = await clients.CreateClient("third-party-upstream").SendAsync(
                    outgoing, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
                if (response.Content.Headers.ContentLength is > 2_000_000)
                    return Results.Json(new { status = 502, message = "Respuesta demasiado grande para previsualizar." });
                await using var stream = await response.Content.ReadAsStreamAsync(ctx.RequestAborted);
                using var buffer = new MemoryStream();
                var bytes = new byte[16_384];
                int count;
                while ((count = await stream.ReadAsync(bytes, ctx.RequestAborted)) > 0)
                {
                    if (buffer.Length + count > 2_000_000)
                        return Results.Json(new { status = 502, message = "Respuesta demasiado grande para previsualizar." });
                    buffer.Write(bytes, 0, count);
                }
                if (!response.IsSuccessStatusCode)
                    return Results.Ok(new { status = (int)response.StatusCode,
                        message = "El servicio rechazó la solicitud. Comprobá tus permisos de lectura.", data = (object?)null });
                JsonNode? parsed;
                try { parsed = JsonNode.Parse(buffer.ToArray()); }
                catch (JsonException) { return Results.Json(new { status = 502, message = "El servicio no devolvió JSON." }); }
                var data = GetNode(parsed, definition.ResponseRoot);
                if (string.IsNullOrWhiteSpace(definition.ResponseRoot) &&
                    (target.Code.StartsWith("config-catalog-", StringComparison.Ordinal) ||
                     target.Code is "pricing-rate-detail" or "pricing-usd-crc" or "pricing-rate-exchange-eur-usd"))
                    data = GetNode(parsed, "data") ?? parsed;
                if (target.Code.StartsWith("config-catalog-", StringComparison.Ordinal))
                    data = ThirdPartyCatalogMetadata.Filter(data, catalogFilters);
                JsonNode projected = data is JsonArray array
                    ? new JsonArray(array.Select(row => (JsonNode?)Project(row, definition.Outputs)).ToArray())
                    : Project(data, definition.Outputs);
                return Results.Ok(new { status = (int)response.StatusCode, data = projected });
            }
            catch (HttpRequestException)
            {
                return Results.Json(new { status = 502, message = "Servicio interno no disponible." });
            }
            catch (TaskCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                return Results.Json(new { status = 504, message = "Se agotó el tiempo de respuesta." });
            }
        });

        // Third parties authenticate exclusively with X-Api-Key, never with Dhole user JWT.
        // Versioned public API; preserve the legacy route for existing consumers.
        foreach (var externalRoute in new[] { "/api/external/{slug}/{id?}", "/api/external/v1/{slug}/{id?}" })
        {
        app.MapMethods(externalRoute, SupportedMethods,
            async (HttpContext ctx, IConfiguration cfg, IOptions<GatewayOptions> gateway,
                ITokenService tokenIssuer, IHttpClientFactory clients, string slug, string? id) =>
            {
                var ct = ctx.RequestAborted;
                if (id is not null && !Identifier.IsMatch(id)) return Results.BadRequest();
                if (!ctx.Request.Headers.TryGetValue("X-Api-Key", out var provided)
                    || provided.Count != 1 || provided[0] is not { Length: > 20 } rawKey
                    || !rawKey.StartsWith("dh_ext_", StringComparison.Ordinal))
                    return Results.Unauthorized();
                await using var db = await Open(cfg, ct);
                await using var definitionCmd = new NpgsqlCommand(
                    "select id,document::text from integrations.public_endpoints where slug=@slug and enabled=true", db);
                definitionCmd.Parameters.AddWithValue("slug", slug);
                Guid definitionId;
                PublishedEndpoint definition;
                await using (var reader = await definitionCmd.ExecuteReaderAsync(ct))
                {
                    if (!await reader.ReadAsync(ct)) return Results.NotFound();
                    definitionId = reader.GetGuid(0);
                    definition = JsonSerializer.Deserialize<PublishedEndpoint>(reader.GetString(1), Json)!;
                }
                var target = ResolveTarget(definition.Target, cfg, gateway.Value);
                if (target is null || !string.Equals(ctx.Request.Method, target.Method, StringComparison.OrdinalIgnoreCase))
                    return Results.NotFound();
                if (!definition.Target.StartsWith("route.", StringComparison.Ordinal) && target.Path.Contains("{id}", StringComparison.Ordinal) != (id is not null))
                    return Results.BadRequest(new { message = "Identificador no válido para esta operación." });
                if (!definition.Target.StartsWith("route.", StringComparison.Ordinal) && target.Path.Contains("{id}", StringComparison.Ordinal) && id is null)
                    return Results.BadRequest(new { message = "Se requiere un identificador." });

                await using var keyCmd = new NpgsqlCommand(
                    "select k.id,k.max_per_minute from integrations.public_keys k join integrations.public_key_endpoints l on l.key_id=k.id where l.endpoint_id=@ep and k.secret_hash=@hash and k.active=true and k.expires_at>now()", db);
                keyCmd.Parameters.AddWithValue("ep", definitionId);
                keyCmd.Parameters.AddWithValue("hash", Sha(rawKey));
                Guid keyId;
                int quota;
                await using (var reader = await keyCmd.ExecuteReaderAsync(ct))
                {
                    if (!await reader.ReadAsync(ct)) return Results.Unauthorized();
                    keyId = reader.GetGuid(0);
                    quota = reader.GetInt32(1);
                }

                await using (var limiter = new NpgsqlCommand(
                    """
                    insert into integrations.public_usage(key_id, minute, count)
                    values (@key, date_trunc('minute', now()), 1)
                    on conflict(key_id,minute) do update set count=integrations.public_usage.count+1
                    where integrations.public_usage.count < @quota
                    returning count
                    """, db))
                {
                    limiter.Parameters.AddWithValue("key", keyId);
                    limiter.Parameters.AddWithValue("quota", quota);
                    if (await limiter.ExecuteScalarAsync(ct) is null)
                        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
                }

                // External callers never choose a URL, service credential, or backend path.
                // All destination roots come from the server-side Gateway registry.
                var prefix = "/api/" + target.Service;
                var route = gateway.Value.Routes.FirstOrDefault(r =>
                    r.Prefix.Equals(prefix, StringComparison.OrdinalIgnoreCase));
                var serviceCredential = ThirdPartyServiceIdentity.GetCredential(target, cfg, tokenIssuer, definition);
                if (route is null || string.IsNullOrWhiteSpace(serviceCredential))
                    return Results.Problem("La identidad interna de integración no está configurada.", statusCode: 503);

                var dynamicRoute = definition.Target.StartsWith("route.", StringComparison.Ordinal);
                if (dynamicRoute && id is not null)
                    return Results.BadRequest(new { message = "En rutas descubiertas, los parámetros se envían como campos de la API." });

                var pathValues = new Dictionary<string, string>(StringComparer.Ordinal);
                var query = new List<string>();
                var catalogFilters = new Dictionary<string, string>(StringComparer.Ordinal);
                JsonObject? body = null;
                if (target.Method == "GET")
                {
                    foreach (var field in definition.Inputs)
                    {
                        var values = ctx.Request.Query[field.Public];
                        if (field.Required && values.All(string.IsNullOrWhiteSpace))
                            return Results.BadRequest(new { message = "Falta el parámetro " + field.Public });
                        if (values.Count > 100) return Results.BadRequest(new { message = "Demasiados valores de filtro." });
                        foreach (var value in values)
                        {
                            if (string.IsNullOrWhiteSpace(value)) continue;
                            if (value.Length > 2048) return Results.BadRequest();
                            if (dynamicRoute && field.Internal.StartsWith("path.", StringComparison.Ordinal))
                            {
                                if (values.Count != 1) return Results.BadRequest(new { message = "Parámetro de ruta duplicado." });
                                pathValues[field.Internal[5..]] = value;
                            }
                            else if (IsCatalogFilter(target, field))
                            {
                                if (values.Count != 1)
                                    return Results.BadRequest(new { message = "Solo se permite un valor por filtro de metadatos." });
                                catalogFilters[field.Internal["metadataJson.".Length..]] = value;
                            }
                            else
                            {
                                var upstreamName = dynamicRoute && field.Internal.StartsWith("query.", StringComparison.Ordinal)
                                    ? field.Internal[6..] : field.Internal;
                                query.Add(Uri.EscapeDataString(upstreamName) + "=" + Uri.EscapeDataString(value));
                            }
                        }
                    }
                    if (ctx.Request.Query.Keys.Any(k => !definition.Inputs.Any(f => f.Public == k)))
                        return Results.BadRequest(new { message = "Parámetro no publicado." });
                }
                else if (definition.Inputs.Count > 0 || definition.Defaults is { Count: > 0 })
                {
                    JsonObject? input;
                    try { input = ctx.Request.ContentLength is > 0
                        ? await ctx.Request.ReadFromJsonAsync<JsonObject>(cancellationToken: ct)
                        : new JsonObject(); }
                    catch (Exception ex) when (ex is JsonException or BadHttpRequestException or InvalidOperationException)
                    { return Results.BadRequest(new { message = "JSON inválido." }); }
                    if (input is null || !ValidIncomingFields(input, definition.Inputs))
                        return Results.BadRequest(new { message = "El cuerpo contiene campos no publicados." });
                    body = new JsonObject();
                    // Server-side fixed values never appear in the public input allowlist.
                    // A consumer submitting any locked field is rejected by ValidIncomingFields.
                    foreach (var (field, value) in definition.Defaults ?? [])
                    {
                        var internalPath = dynamicRoute && field.StartsWith("body.", StringComparison.Ordinal)
                            ? field[5..] : field;
                        var node = JsonNode.Parse(value.GetRawText());
                        SetNode(body, internalPath, node);
                    }
                    foreach (var field in definition.Inputs)
                    {
                        var flatProvided = input.TryGetPropertyValue(field.Public, out var flat);
                        var nested = field.Internal != field.Public ? GetNode(input, field.Internal) : null;
                        if (flatProvided && nested is not null)
                            return Results.BadRequest(new { message = "Campo duplicado: " + field.Public });
                        var value = flatProvided ? flat : nested;
                        if (field.Required && value is null)
                            return Results.BadRequest(new { message = "Falta " + field.Public });
                        if (value is null) continue;
                        if (dynamicRoute && field.Internal.StartsWith("path.", StringComparison.Ordinal))
                        {
                            if (value is not JsonValue) return Results.BadRequest(new { message = "Parámetro de ruta inválido." });
                            pathValues[field.Internal[5..]] = value.ToString();
                        }
                        else if (dynamicRoute && field.Internal.StartsWith("query.", StringComparison.Ordinal))
                        {
                            if (value is not JsonValue) return Results.BadRequest(new { message = "Parámetro de consulta inválido." });
                            query.Add(Uri.EscapeDataString(field.Internal[6..]) + "=" + Uri.EscapeDataString(value.ToString()));
                        }
                        else if (dynamicRoute && field.Internal == "body")
                        {
                            if (value is not JsonObject obj) return Results.BadRequest(new { message = "body debe ser un objeto JSON." });
                            body = (JsonObject)obj.DeepClone();
                        }
                        else
                        {
                            var internalPath = dynamicRoute && field.Internal.StartsWith("body.", StringComparison.Ordinal)
                                ? field.Internal[5..] : field.Internal;
                            SetNode(body, internalPath, value.DeepClone());
                        }
                    }
                }
                else if (ctx.Request.ContentLength is > 0)
                    return Results.BadRequest(new { message = "Este endpoint no recibe cuerpo JSON." });

                var suffix = dynamicRoute
                    ? ThirdPartyRouteDiscovery.BuildPath(target.Path, pathValues)
                    : target.Path.Replace("{id}", Uri.EscapeDataString(id ?? ""), StringComparison.Ordinal)
                        .Replace("{catalogGroupSlug}", Uri.EscapeDataString(target.CatalogSlug ?? ""), StringComparison.Ordinal);
                if (suffix is null)
                    return Results.BadRequest(new { message = "Faltan parámetros para formar la ruta interna." });
                if (route.StripPrefix) suffix = suffix[prefix.Length..];
                var destination = route.Destination.TrimEnd('/') + suffix;
                if (query.Count > 0) destination += "?" + string.Join("&", query);
                if (!Uri.TryCreate(destination, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                    return Results.Problem(statusCode: 503);
                var outgoing = new HttpRequestMessage(new HttpMethod(target.Method), uri);
                outgoing.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", serviceCredential);
                outgoing.Headers.TryAddWithoutValidation("X-Correlation-Id", ctx.TraceIdentifier);
                if (target.Method == "POST")
                {
                    var idempotencyKey = ctx.Request.Headers["Idempotency-Key"].ToString();
                    if (idempotencyKey.Length is < 8 or > 128 || idempotencyKey.Any(char.IsControl))
                        return Results.BadRequest(new { message = "POST requiere Idempotency-Key (8 a 128 caracteres)." });
                    outgoing.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
                }
                if (body is not null && (body.Count > 0 || definition.Inputs.Any(f => f.Internal == "body")))
                    outgoing.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

                var started = System.Diagnostics.Stopwatch.StartNew();
                int status = 502;
                try
                {
                    using (outgoing)
                    using (var response = await clients.CreateClient("third-party-upstream").SendAsync(outgoing, ct))
                    {
                        status = (int)response.StatusCode;
                        if (response.StatusCode == HttpStatusCode.NoContent)
                            return Results.NoContent();
                        var raw = await response.Content.ReadAsStringAsync(ct);
                        if (!response.IsSuccessStatusCode)
                            return Results.Json(new { code = "External.UpstreamRejected", status, traceId = ctx.TraceIdentifier },
                                statusCode: status >= 400 && status <= 599 ? status : 502);
                        JsonNode? parsed;
                        try { parsed = JsonNode.Parse(raw); }
                        catch (JsonException) { return Results.Problem("Respuesta no JSON del servicio interno.", statusCode: 502); }
                        var data = GetNode(parsed, definition.ResponseRoot);
                        if (string.IsNullOrWhiteSpace(definition.ResponseRoot) &&
                            target.Code.StartsWith("config-catalog-", StringComparison.Ordinal))
                            data = GetNode(parsed, "data") ?? parsed;
                        // Pricing uses ApiResponse<T> for details, rate creation and exchange rates.
                        // A plain null ResponseRoot on older contracts should still unwrap them.
                        if (string.IsNullOrWhiteSpace(definition.ResponseRoot) &&
                            target.Code is "pricing-rate-detail" or "pricing-rate-create" or
                                "pricing-usd-crc" or "pricing-rate-exchange-eur-usd")
                            data = GetNode(parsed, "data") ?? parsed;

                        // The rate list has a pagination envelope; field selectors refer to
                        // properties on each RateDto, not the page wrapper. Preserve only
                        // pagination metadata, and project every row by the configured fields.
                        if (target.Code == "pricing-rates-list")
                        {
                            var page = GetNode(data, "data") ?? data;
                            var items = GetNode(page, "items") as JsonArray;
                            if (items is null)
                                return Results.Problem("Formato de lista paginada inesperado.", statusCode: 502);
                            var output = new JsonObject
                            {
                                ["items"] = new JsonArray(items.Select(row =>
                                    (JsonNode?)Project(row, definition.Outputs)).ToArray()),
                            };
                            foreach (var key in new[] { "totalCount", "pageNumber", "pageSize", "totalPages" })
                                if (GetNode(page, key) is { } metadata)
                                    output[key] = metadata.DeepClone();
                            return Results.Json(output, statusCode: status);
                        }

                        if (target.Code.StartsWith("config-catalog-", StringComparison.Ordinal))
                            data = ThirdPartyCatalogMetadata.Filter(data, catalogFilters);
                        JsonNode projected = data is JsonArray array
                            ? new JsonArray(array.Select(row => (JsonNode?)Project(row, definition.Outputs)).ToArray())
                            : Project(data, definition.Outputs);
                        return Results.Json(projected, statusCode: status);
                    }
                }
                catch (HttpRequestException)
                {
                    return Results.Problem("El servicio interno no está disponible.", statusCode: 502);
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    return Results.Problem("Tiempo de respuesta agotado.", statusCode: 504);
                }
                finally
                {
                    try
                    {
                        await using var audit = new NpgsqlCommand(
                            "insert into integrations.public_audit(endpoint_id,key_id,method,http_status,duration_ms) values(@e,@k,@m,@s,@d)", db);
                        audit.Parameters.AddWithValue("e", definitionId);
                        audit.Parameters.AddWithValue("k", keyId);
                        audit.Parameters.AddWithValue("m", target.Method);
                        audit.Parameters.AddWithValue("s", status);
                        audit.Parameters.AddWithValue("d", started.ElapsedMilliseconds);
                        await audit.ExecuteNonQueryAsync(CancellationToken.None);
                        await using var used = new NpgsqlCommand(
                            "update integrations.public_keys set last_used_at=now() where id=@k", db);
                        used.Parameters.AddWithValue("k", keyId);
                        await used.ExecuteNonQueryAsync(CancellationToken.None);
                    }
                    catch (NpgsqlException) { /* Integration response is not replaced by audit failures. */ }
                }
            }).AllowAnonymous();
        }
    }

    private static JsonNode? GetNode(JsonNode? node, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return node;
        foreach (var segment in path.Split('.'))
        {
            if (node is JsonObject obj)
                node = obj[segment];
            else if (node is JsonArray array)
                node = new JsonArray(array.Select(item =>
                    item is JsonObject child ? child[segment]?.DeepClone() : null).ToArray());
            else
                return null;
        }
        return node;
    }

    private static bool IsCatalogFilter(ApprovedTarget target, PublishedField field) =>
        target.Code.StartsWith("config-catalog-", StringComparison.Ordinal) &&
        field.Internal.StartsWith("metadataJson.", StringComparison.Ordinal);

    private static JsonObject Project(JsonNode? source, IEnumerable<PublishedField> fields)
    {
        var result = new JsonObject();
        foreach (var field in fields)
        {
            // A few approved Pricing operations return a JSON scalar (for example,
            // requesting a tariff returns a GUID). Allow mapping that single value
            // explicitly as "value" without revealing any other upstream fields.
            var node = source is JsonValue && field.Internal == "value"
                ? source
                : field.Internal == "metadata" || field.Internal.StartsWith("metadataJson.", StringComparison.Ordinal)
                    ? ThirdPartyCatalogMetadata.Read(source, field.Internal)
                    : GetNode(source, field.Internal);
            if (node is not null) result[field.Public] = node.DeepClone();
        }
        return result;
    }

    private static bool ValidIncomingFields(JsonObject input, IEnumerable<PublishedField> fields)
    {
        var mappings = fields.ToArray();
        var names = mappings.Select(f => f.Public).ToHashSet(StringComparer.Ordinal);
        var paths = mappings.Select(f => f.Internal).ToHashSet(StringComparer.Ordinal);

        bool IsAllowed(string path, JsonNode? node)
        {
            if (paths.Contains(path)) return true;
            if (node is JsonObject nested)
                return nested.All(entry => IsAllowed(path + "." + entry.Key, entry.Value));
            // Arrays and scalar values must be selected explicitly.
            return false;
        }

        return input.All(entry => names.Contains(entry.Key) || IsAllowed(entry.Key, entry.Value));
    }

    private static void SetNode(JsonObject target, string path, JsonNode value)
    {
        var segments = path.Split('.');
        var current = target;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (current[segments[i]] is not JsonObject) current[segments[i]] = new JsonObject();
            current = (JsonObject)current[segments[i]]!;
        }
        current[segments[^1]] = value;
    }

    private static string? Validate(PublishedEndpoint d, IConfiguration cfg, GatewayOptions gateway)
    {
        if (!Slug.IsMatch(d.Slug) || string.IsNullOrWhiteSpace(d.Name) || d.Name.Length > 100)
            return "Nombre o identificador de API inválido.";
        var target = ResolveTarget(d.Target, cfg, gateway);
        if (target is null) return "Seleccioná un endpoint interno aprobado.";
        if (d.Enabled && !ThirdPartyServiceIdentity.IsReady(target, cfg))
            return "Configurá la identidad técnica de esta operación antes de publicarla.";
        if (d.Enabled && ThirdPartyServiceIdentity.UsesAutomaticPricingRequestIdentity(target, cfg))
        {
            if (d.Inputs.Any(field => field.Internal == "sellerUserId"))
                return "El vendedor no puede ser un campo público: fijalo desde CRM o dejalo vacío para Castro Fallas.";
            if (d.Defaults?.TryGetValue("sellerUserId", out var sellerDefault) == true &&
                (sellerDefault.ValueKind != JsonValueKind.String ||
                 !Guid.TryParse(sellerDefault.GetString(), out var sellerId) || sellerId == Guid.Empty))
                return "El vendedor predeterminado debe ser un usuario válido de Auth.";
        }
        var dynamicRoute = d.Target.StartsWith("route.", StringComparison.Ordinal);
        // Legacy templates have strictly typed field catalogues. Dynamic routes are
        // selected by administrators; arbitrary fields are constrained by the source
        // name grammar and by the route-scoped upstream JWT.
        var allowedInputs = ThirdPartyFieldCatalog.Inputs(target.Code);
        var allowedOutputs = ThirdPartyFieldCatalog.Outputs(target.Code);
        if (dynamicRoute)
        {
            var requiredPath = ThirdPartyRouteDiscovery.PathNames(target.Path);
            if (requiredPath.Any(name => !d.Inputs.Any(f =>
                    f.Internal == "path." + name && f.Required)))
                return "Faltan los parámetros obligatorios de la ruta interna.";
            if (d.Inputs.Any(f =>
                !(f.Internal == "body" || f.Internal.StartsWith("body.", StringComparison.Ordinal) ||
                  f.Internal.StartsWith("path.", StringComparison.Ordinal) ||
                  f.Internal.StartsWith("query.", StringComparison.Ordinal))))
                return "Los campos de entrada requieren origen path., query. o body.";
            if (d.Inputs.Any(f => f.Internal.StartsWith("path.", StringComparison.Ordinal) &&
                 !requiredPath.Contains(f.Internal[5..])))
                return "No se permite alterar parámetros de ruta no declarados.";
        }
        if (d.Defaults is { Count: > 0 } && target.Method is not ("POST" or "PUT" or "PATCH"))
            return "Los valores predeterminados solo se permiten en POST, PUT y PATCH.";
        if (d.Defaults is { Count: > 64 }) return "Demasiados valores predeterminados.";
        if (d.Defaults is not null)
        {
            foreach (var (field, value) in d.Defaults)
            {
                if (!Source.IsMatch(field) || value.ValueKind is JsonValueKind.Undefined ||
                    field.Length > 160 || value.GetRawText().Length > 8192)
                    return "Valor predeterminado inválido o demasiado largo.";
                if (d.Inputs.Any(x => x.Internal == field ||
                    x.Internal.StartsWith(field + ".", StringComparison.Ordinal) ||
                    field.StartsWith(x.Internal + ".", StringComparison.Ordinal)) ||
                    d.Defaults.Keys.Any(x => x != field && (x.StartsWith(field + ".", StringComparison.Ordinal) ||
                        field.StartsWith(x + ".", StringComparison.Ordinal))))
                    return "Un campo no puede ser público y predeterminado a la vez.";
                if (dynamicRoute)
                {
                    if (!field.StartsWith("body.", StringComparison.Ordinal) ||
                        !Source.IsMatch(field) || d.Inputs.Any(x => x.Internal == "body"))
                        return "Solo se pueden fijar campos internos body.campo en rutas descubiertas.";
                }
                else if (!allowedInputs.Any(x => x.Internal == field))
                    return "El campo predeterminado no pertenece al contrato aprobado.";
            }
        }
        if (!dynamicRoute && (d.Inputs.Any(f => !allowedInputs.Any(x => x.Public == f.Public && x.Internal == f.Internal && (!x.Required || f.Required))) ||
            d.Outputs.Any(f => !allowedOutputs.Any(x => x.Public == f.Public && x.Internal == f.Internal))))
            return "Seleccioná los campos disponibles para esta operación.";
        if (!dynamicRoute && allowedInputs.Any(x => x.Required &&
            !d.Inputs.Any(f => f.Public == x.Public && f.Internal == x.Internal && f.Required) &&
            !(d.Defaults?.ContainsKey(x.Internal) ?? false)))
            return "Faltan campos obligatorios de la operación.";
        if (target.Code == "pricing-rate-request-create")
        {
            var wholePayload = d.Inputs.Any(f => f.Internal == "payload");
            var nestedPayload = d.Inputs.Any(f => f.Internal.StartsWith("payload.", StringComparison.Ordinal));
            var defaultPayload = d.Defaults?.Keys.Any(x => x == "payload" || x.StartsWith("payload.", StringComparison.Ordinal)) == true;
            if (!wholePayload && !nestedPayload && !defaultPayload)
                return "Seleccioná los datos de la solicitud o el payload completo.";
            if ((wholePayload || d.Defaults?.ContainsKey("payload") == true) &&
                (nestedPayload || d.Defaults?.Keys.Any(x => x.StartsWith("payload.", StringComparison.Ordinal)) == true))
                return "Elegí payload completo o campos individuales, no ambos.";
        }
        if (d.Outputs.Count > 256 || d.Inputs.Count > 256 || (target.Method == "GET" && d.Outputs.Count < 1))
            return "Elegí al menos un campo de respuesta para GET y hasta 256 campos por sección.";
        if (d.Outputs.Concat(d.Inputs).Any(f => !Field.IsMatch(f.Public) || !Source.IsMatch(f.Internal)))
            return "Los nombres de los campos deben ser identificadores válidos.";
        if (d.Inputs.Select(f => f.Public).Distinct(StringComparer.Ordinal).Count() != d.Inputs.Count ||
            d.Outputs.Select(f => f.Public).Distinct(StringComparer.Ordinal).Count() != d.Outputs.Count)
            return "Los campos públicos no pueden repetirse.";
        if (!string.IsNullOrEmpty(d.ResponseRoot) && !Source.IsMatch(d.ResponseRoot))
            return "Ruta de datos de respuesta inválida.";
        return null;
    }

    private static ApprovedTarget? ResolveTarget(string code, IConfiguration cfg, GatewayOptions gateway) =>
        code.StartsWith("route.", StringComparison.Ordinal)
            ? ThirdPartyRouteDiscovery.Resolve(code, cfg, gateway)
            : Targets(cfg).FirstOrDefault(t => t.Code == code);

    private static List<ApprovedTarget> Targets(IConfiguration cfg)
    {
        return (cfg.GetSection("ThirdParty:Targets").Get<List<ApprovedTarget>>() ?? [])
            .Where(t => SupportedMethods.Contains(t.Method) &&
                        PublicServices.Contains(t.Service) &&
                        t.Path.StartsWith("/api/" + t.Service + "/", StringComparison.OrdinalIgnoreCase) &&
                        !t.Path.Contains('?') &&
                        !t.Path.Contains('#') &&
                        !t.Path.Contains("..", StringComparison.Ordinal) &&
                        !t.Path.Contains("//", StringComparison.Ordinal) &&
                        Regex.IsMatch(t.Path, "^/api/[a-z-]+/[a-zA-Z0-9_/{}/.-]+$") &&
                        (t.Path.IndexOf('{') < 0 ||
                         t.Path.EndsWith("/{id}", StringComparison.Ordinal) ||
                         (t.Service.Equals("config", StringComparison.OrdinalIgnoreCase) &&
                          t.Path.Equals("/api/config/catalog-items/by-group/{catalogGroupSlug}", StringComparison.Ordinal) &&
                          !string.IsNullOrWhiteSpace(t.CatalogSlug) &&
                          Regex.IsMatch(t.CatalogSlug, "^[a-z0-9-]{2,64}$"))))
            .Select(t => t with {
                Ready = ThirdPartyServiceIdentity.IsReady(t, cfg),
                InputFields = ThirdPartyFieldCatalog.Inputs(t.Code),
                OutputFields = ThirdPartyFieldCatalog.Outputs(t.Code),
                NestedInputFields = ThirdPartyFieldCatalog.Inputs(t.Code)
                    .Where(field => field.Type is "lista" or "JSON")
                    .ToDictionary(field => field.Public,
                        field => ThirdPartyFieldCatalog.NestedInputFieldsForTarget(t.Code, field.Internal))
            })
            .ToList();
    }

    private static void AddDefinitionParams(NpgsqlCommand cmd, PublishedEndpoint definition)
    {
        cmd.Parameters.AddWithValue("id", definition.Id);
        cmd.Parameters.AddWithValue("slug", definition.Slug);
        cmd.Parameters.Add(new NpgsqlParameter("doc", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(definition, Json) });
    }

    private static bool Authorized(HttpContext ctx, string requiredScope)
    {
        if (ctx.User.Identity?.IsAuthenticated != true) return false;
        return ctx.User.Claims.Where(c => c.Type is "scope" or "scp" or "scopes")
            .SelectMany(c => c.Value.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries))
            .Contains(requiredScope, StringComparer.OrdinalIgnoreCase);
    }

    private static string Sha(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static async Task<NpgsqlConnection> Open(IConfiguration cfg, CancellationToken ct)
    {
        var connectionString = cfg["ThirdParty:ConnectionString"];
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("ThirdParty:ConnectionString no configurada.");
        var db = new NpgsqlConnection(connectionString);
        await db.OpenAsync(ct);
        return db;
    }
}
