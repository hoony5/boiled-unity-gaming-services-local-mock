using System.Net;
using System.Text.Json;
using System.Threading;
using Microsoft.AspNetCore.Http.Json;
using UgsLocalMock;

int port = 5055;
if (Environment.GetEnvironmentVariable("UGS_MOCK_PORT") is string rawPort &&
    (!int.TryParse(rawPort, out port) || port is < 1 or > 65535))
    throw new InvalidOperationException("UGS_MOCK_PORT must be 1..65535.");

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, port));
builder.Services.Configure<JsonOptions>(options =>
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
builder.Services.AddSingleton(new CloudSaveStore(
    Environment.GetEnvironmentVariable("UGS_MOCK_DATA_PATH") ??
    Path.Combine(AppContext.BaseDirectory, "data", "cloud-save.json")));
builder.Services.AddSingleton(new ModuleRegistry(
    Environment.GetEnvironmentVariable("UGS_MOCK_MODULES_PATH") ??
    Path.Combine(AppContext.BaseDirectory, "data", "modules.json")));
builder.Services.AddSingleton<UsageMeter>();
var app = builder.Build();

// Never bind publicly. Tokens are intentionally local-only fixtures, not UGS
// JWTs. Production credentials and remote Unity endpoints are not consulted.
app.Use(async (context, next) =>
{
    if (context.Request.Path == "/health")
    { await next(); return; }
    string? authorization = context.Request.Headers.Authorization;
    string? token = authorization?.StartsWith("Bearer ", StringComparison.Ordinal)
        == true ? authorization[7..] : null;
    string serviceToken = Environment.GetEnvironmentVariable("UGS_MOCK_SERVICE_TOKEN")
        ?? "local-service";
    if (token == serviceToken)
        context.Items["local-service"] = true;
    else if (token != null && token.StartsWith("local-player:",
                 StringComparison.Ordinal) &&
             CloudSaveStore.ValidId(token[13..]))
        context.Items["local-player"] = token[13..];
    else
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new
        { type = "problems/basic", title = "unauthorized", status = 401 });
        return;
    }
    await next();
});

app.MapGet("/health", () => Results.Ok(new
{
    status = "local-only", provider = "Generic UGS development mock",
    cloudCode = "project-scoped module registry (static/proxy/error/unbound)",
    cloudSave = "protected/custom CAS"
}));

app.MapGet("/__local/usage", (HttpContext context, UsageMeter meter) =>
    Service(context) ? Results.Ok(meter.Snapshot()) : Results.StatusCode(403));

app.MapGet("/__local/cost-estimate", (HttpContext context, UsageMeter meter,
    decimal? cloudCodePerMillion, decimal? cloudSaveReadPerMillion,
    decimal? cloudSaveWritePerMillion) =>
{
    if (!Service(context)) return Results.StatusCode(403);
    var counts = meter.Snapshot();
    if (cloudCodePerMillion < 0 || cloudSaveReadPerMillion < 0 ||
        cloudSaveWritePerMillion < 0) return Results.BadRequest(new
        { error = "Rates must be non-negative." });
    decimal? estimate = cloudCodePerMillion.HasValue &&
        cloudSaveReadPerMillion.HasValue && cloudSaveWritePerMillion.HasValue
        ? counts.CloudCodeRequests * cloudCodePerMillion.Value / 1_000_000m +
          counts.CloudSaveReads * cloudSaveReadPerMillion.Value / 1_000_000m +
          counts.CloudSaveWrites * cloudSaveWritePerMillion.Value / 1_000_000m
        : null;
    return Results.Ok(new
    {
        counts, estimatedVariableCost = estimate,
        unit = "caller-supplied currency; no official price inferred",
        note = "Request-only estimate; excludes storage, egress, included tiers and taxes. No performance benchmark."
    });
});

app.MapGet("/v1/data/projects/{projectId}/players/{playerId}/protected/items",
    (HttpContext context, CloudSaveStore store, UsageMeter meter,
        string projectId, string playerId) => ReadItems(context, store, meter,
        "protected", projectId, playerId, false));

app.MapPost("/v1/data/projects/{projectId}/players/{playerId}/protected/items",
    (HttpContext context, CloudSaveStore store, UsageMeter meter,
        string projectId, string playerId) => WriteItem(context, store, meter,
        "protected", projectId, playerId));

app.MapGet("/v1/data/projects/{projectId}/custom/{customId}/private/items",
    (HttpContext context, CloudSaveStore store, UsageMeter meter,
        string projectId, string customId) => ReadItems(context, store, meter,
        "custom-private", projectId, customId, true));

app.MapPost("/v1/data/projects/{projectId}/custom/{customId}/private/items",
    (HttpContext context, CloudSaveStore store, UsageMeter meter,
        string projectId, string customId) => WriteItem(context, store, meter,
        "custom-private", projectId, customId));

app.MapCloudCodeRoutes();
app.Run();

static bool Service(HttpContext context) =>
    context.Items.TryGetValue("local-service", out object? value) && value is true;

static IResult ReadItems(HttpContext context, CloudSaveStore store,
    UsageMeter meter, string scope, string project, string owner, bool serviceOnly)
{
    if (!CloudSaveStore.ValidId(project) || !CloudSaveStore.ValidId(owner))
        return Results.BadRequest(new { error = "Invalid project or owner." });
    if (serviceOnly && !Service(context) ||
        !serviceOnly && !Service(context) &&
        !string.Equals(context.Items["local-player"] as string, owner,
            StringComparison.Ordinal)) return Results.StatusCode(403);
    var keys = context.Request.Query["keys"].SelectMany(value =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)).ToArray();
    if (keys.Length > 20 || keys.Any(key => !CloudSaveStore.ValidKey(key)))
        return Results.BadRequest(new { error = "Invalid key query." });
    string? after = context.Request.Query["after"];
    if (after != null && !CloudSaveStore.ValidKey(after))
        return Results.BadRequest(new { error = "Invalid cursor." });
    meter.Read();
    return Results.Ok(store.Get(scope, project, owner, keys, after));
}

static async Task<IResult> WriteItem(HttpContext context, CloudSaveStore store,
    UsageMeter meter, string scope, string project, string owner)
{
    if (!Service(context)) return Results.StatusCode(403);
    if (!CloudSaveStore.ValidId(project) || !CloudSaveStore.ValidId(owner))
        return Results.BadRequest(new { error = "Invalid project or owner." });
    if (context.Request.ContentLength is > 5_500_000)
        return Results.StatusCode(413);
    JsonDocument request;
    try { request = await JsonDocument.ParseAsync(context.Request.Body); }
    catch (JsonException) { return Results.BadRequest(new { error = "Invalid JSON." }); }
    using (request)
    {
        JsonElement root = request.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("key", out JsonElement keyValue) ||
            keyValue.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("value", out JsonElement value) ||
            value.ValueKind == JsonValueKind.Undefined)
            return Results.BadRequest(new { error = "key and value are required." });
        string? key = keyValue.GetString();
        string? writeLock = null;
        if (root.TryGetProperty("writeLock", out JsonElement lockValue))
        {
            if (lockValue.ValueKind is not (JsonValueKind.Null or JsonValueKind.String))
                return Results.BadRequest(new { error = "Invalid writeLock." });
            writeLock = lockValue.ValueKind == JsonValueKind.String
                ? lockValue.GetString() : null;
        }
        if (key == null || !CloudSaveStore.ValidKey(key))
            return Results.BadRequest(new { error = "Invalid key." });
        meter.Write();
        var result = store.Set(scope, project, owner, key, value, writeLock);
        return result.Status == 200
            ? Results.Ok(new { writeLock = result.WriteLock })
            : Results.Json(new { type = "problems/basic", title = result.Error,
                status = result.Status }, statusCode: result.Status);
    }
}

namespace UgsLocalMock
{
    public sealed class UsageMeter
    {
        private long _cloudCode;
        private long _reads;
        private long _writes;
        public void CloudCode() => Interlocked.Increment(ref _cloudCode);
        public void Read() => Interlocked.Increment(ref _reads);
        public void Write() => Interlocked.Increment(ref _writes);
        public UsageCounts Snapshot() => new(
            Interlocked.Read(ref _cloudCode), Interlocked.Read(ref _reads),
            Interlocked.Read(ref _writes));
    }
    public sealed record UsageCounts(long CloudCodeRequests, long CloudSaveReads,
        long CloudSaveWrites);
}
