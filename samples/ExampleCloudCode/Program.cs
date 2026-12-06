using System.Net;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
if (!int.TryParse(Environment.GetEnvironmentVariable("EXAMPLE_CLOUD_CODE_PORT"),
        out int port) || port is < 1 or > 65535)
    throw new InvalidOperationException("EXAMPLE_CLOUD_CODE_PORT required.");
builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, port));
var app = builder.Build();
app.MapGet("/health", () => Results.Ok(new { status = "example-ready" }));
app.MapPost("/invoke", (JsonElement request) =>
{
    if (request.ValueKind != JsonValueKind.Object ||
        !request.TryGetProperty("params", out JsonElement parameters) ||
        parameters.ValueKind != JsonValueKind.Object)
        return Results.BadRequest(new { error = "params object required." });
    return Results.Ok(new
    {
        output = new { module = "ExampleCloudCode", received = parameters }
    });
});
app.Run();
