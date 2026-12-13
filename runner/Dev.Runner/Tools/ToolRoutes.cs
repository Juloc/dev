using System.Text.Json;

namespace Dev.Runner.Tools;

public sealed record AutoRequest(bool? On);

/// <summary>The four tool calls of the page link (Bearer key is checked before, by the runner's middleware). Only a name from the registry reaches the manager.</summary>
public static class ToolRoutes
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app, ToolManager tools)
    {
        app.MapGet("/v1/tools", () => Results.Json(new { tools = tools.List() }, Json));
        // 202: the download runs on; the page reads GET /v1/tools (updating, version, lastError)
        app.MapPost("/v1/tools/{name}/update", (string name) => Results.Json(tools.StartUpdate(name).Status with { Updating = true }, Json, statusCode: 202));
        app.MapPost("/v1/tools/{name}/rollback", (string name) => Results.Json(tools.Rollback(name), Json));
        app.MapPost("/v1/tools/{name}/auto", async (HttpContext ctx, string name) =>
        {
            AutoRequest? req;
            try { req = await JsonSerializer.DeserializeAsync<AutoRequest>(ctx.Request.Body, Json); }
            catch (JsonException) { throw new ApiException(400, "bad_request", "the body is not valid JSON"); }
            if (req?.On is not { } on) throw new ApiException(400, "bad_request", "on must be true or false");
            return Results.Json(tools.SetAutomatic(name, on), Json);
        });
    }
}
