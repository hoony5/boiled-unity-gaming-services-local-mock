using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace UgsLocalMock;

public static class CloudCodeRoutes
{
    private static readonly HttpClient ProxyClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    }) { Timeout = TimeSpan.FromSeconds(10) };

    public static void MapCloudCodeRoutes(this WebApplication app)
    {
        app.MapGet("/__local/modules", (HttpContext context,
            ModuleRegistry registry, string? projectId) =>
        {
            if (!Service(context)) return Results.StatusCode(403);
            if (projectId != null && !CloudSaveStore.ValidId(projectId))
                return Results.BadRequest(new { error = "Invalid projectId." });
            return Results.Ok(new { modules = registry.List(projectId) });
        });

        app.MapPost("/__local/modules/register", async (HttpContext context,
            ModuleRegistry registry) =>
        {
            if (!Service(context)) return Results.StatusCode(403);
            ModuleRegistrationRequest? request;
            try { request = await context.Request.ReadFromJsonAsync<ModuleRegistrationRequest>(); }
            catch (Exception ex) when (ex is JsonException or BadHttpRequestException)
            { return Results.BadRequest(new { error = "Invalid module registration JSON." }); }
            if (request == null) return Results.BadRequest(new { error = "Registration required." });
            var result = registry.Register(request);
            return result.Status == 200
                ? Results.Ok(result.Registration)
                : Results.Json(new { error = result.Error }, statusCode: result.Status);
        });

        app.MapDelete("/__local/modules/{projectId}/{moduleName}/{functionName}",
            (HttpContext context, ModuleRegistry registry, string projectId,
                string moduleName, string functionName, long? expectedRevision) =>
            {
                if (!Service(context)) return Results.StatusCode(403);
                if (expectedRevision == null)
                    return Results.BadRequest(new { error = "expectedRevision is required." });
                var result = registry.Unregister(projectId, moduleName,
                    functionName, expectedRevision.Value);
                return result.Status == 200
                    ? Results.Ok(new { removed = true })
                    : Results.Json(new { error = result.Error }, statusCode: result.Status);
            });

        app.MapPost("/v1/projects/{projectId}/modules/{moduleName}/{functionName}",
            InvokeAsync);
    }

    private static bool Service(HttpContext context) =>
        context.Items.TryGetValue("local-service", out var value) && value is true;

    private static async Task<IResult> InvokeAsync(HttpContext context,
        ModuleRegistry registry, UsageMeter meter,
        string projectId, string moduleName, string functionName)
    {
        if (!CloudSaveStore.ValidId(projectId) ||
            !CloudSaveStore.ValidId(moduleName) ||
            !CloudSaveStore.ValidId(functionName))
            return Results.BadRequest(new { error = "Invalid Cloud Code route." });

        ModuleRegistration? registration = registry.Find(projectId,
            moduleName, functionName);
        if (registration == null)
            return Results.NotFound(new { error = "Module function not registered." });
        if (context.Request.ContentLength is > 65_536)
            return Results.StatusCode(413);
        if (!string.Equals(context.Request.ContentType?.Split(';')[0].Trim(),
                "application/json", StringComparison.OrdinalIgnoreCase))
            return Results.StatusCode(415);

        JsonDocument payload;
        try
        {
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[8192];
            int size;
            while ((size = await context.Request.Body.ReadAsync(chunk,
                       context.RequestAborted)) != 0)
            {
                if (buffer.Length + size > 65_536)
                    return Results.StatusCode(413);
                buffer.Write(chunk, 0, size);
            }
            buffer.Position = 0;
            payload = await JsonDocument.ParseAsync(buffer,
                cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        { return Results.BadRequest(new { error = "Malformed JSON." }); }

        using (payload)
        {
            if (payload.RootElement.ValueKind != JsonValueKind.Object ||
                !payload.RootElement.TryGetProperty("params", out var parameters) ||
                parameters.ValueKind != JsonValueKind.Object)
                return Results.BadRequest(new { error = "params object required." });

            meter.CloudCode();
            switch (registration.Mode)
            {
                case "static":
                    return Results.Ok(new { output = registration.Output });
                case "error":
                    return Results.Json(new { error = "Registered local failure fixture." },
                        statusCode: registration.StatusCode);
                case "unbound":
                    return Results.Json(new { error = "Module is registered but not bound." },
                        statusCode: 501);
                case "proxy":
                    return await ForwardAsync(registration, parameters,
                        context.RequestAborted);
                default:
                    return Results.StatusCode(501);
            }
        }
    }

    private static async Task<IResult> ForwardAsync(ModuleRegistration registration,
        JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!ModuleRegistry.ValidLoopbackUrl(registration.TargetUrl))
            return Results.StatusCode(502);

        // The forwarded payload matches the UGS Cloud Code module request
        // envelope. Local tokens, authorization and caller headers are NEVER
        // forwarded to the registered project module handler.
        using var request = new HttpRequestMessage(HttpMethod.Post,
            registration.TargetUrl);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new { @params = parameters }),
            Encoding.UTF8, "application/json");
        try
        {
            using var response = await ProxyClient.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return Results.Json(new
                { error = "Local project module handler returned failure." },
                    statusCode: (int)response.StatusCode);
            if (response.Content.Headers.ContentLength is > 1_048_576)
                return Results.StatusCode(502);
            byte[] content = await response.Content.ReadAsByteArrayAsync(
                cancellationToken);
            if (content.Length > 1_048_576) return Results.StatusCode(502);
            using var json = JsonDocument.Parse(content);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("output", out _))
                return Results.Json(new { error = "Module response missing output envelope." },
                    statusCode: 502);
            return Results.Content(Encoding.UTF8.GetString(content),
                "application/json", statusCode: 200);
        }
        catch (Exception ex) when (ex is HttpRequestException or
            TaskCanceledException or JsonException)
        {
            return Results.Json(new { error = "Local project module handler unavailable or invalid." },
                statusCode: 502);
        }
    }
}
