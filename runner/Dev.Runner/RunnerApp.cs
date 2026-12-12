using System.Reflection;
using System.Text.Json;

namespace Dev.Runner;

/// <summary>The page link: HTTP and JSON under /v1/, every request with the bearer key.</summary>
public static class RunnerApp
{
    public const int MaxBody = 16 * 1024;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Version => typeof(RunnerApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";

    public static WebApplication Build(RunnerConfig config, string hookCommandPrefix, string listenUrl)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(listenUrl);
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = MaxBody);
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var sessions = new SessionService(config, new Tmux(config), hookCommandPrefix, TimeProvider.System);

        app.Use(async (ctx, next) =>
        {
            try
            {
                if (!KeyCheck.Matches(ctx.Request.Headers.Authorization, config.KeySha256))
                    throw new ApiException(401, "unauthorized", "the key is missing or wrong");
                await next();
            }
            catch (ApiException e) { await Fail(ctx, e); }
            catch (BadHttpRequestException) { await Fail(ctx, new ApiException(413, "body_too_large", "the body is too large")); }
            catch (Exception) when (!ctx.Response.HasStarted) { await Fail(ctx, new ApiException(500, "internal", "the runner failed")); }
        });

        app.MapGet("/v1/health", () => Results.Json(new { ok = true, version = Version }, Json));
        app.MapGet("/v1/accounts", () => Results.Json(new { accounts = sessions.Accounts() }, Json));
        app.MapGet("/v1/projects", () => Results.Json(new { projects = sessions.Projects() }, Json));
        app.MapGet("/v1/sessions", () => Results.Json(new { sessions = sessions.List() }, Json));
        app.MapPost("/v1/sessions", async (HttpContext ctx) =>
        {
            var req = await ReadBody(ctx);
            return Results.Json(sessions.Start(req), Json, statusCode: 201);
        });
        app.MapPost("/v1/sessions/{id}/stop", (string id) => Results.Json(sessions.Stop(ParseId(id)), Json));
        app.MapGet("/v1/sessions/{id}/events", (string id, int? after) =>
            Results.Json(new { events = sessions.Events(ParseId(id), after ?? 0) }, Json));
        return app;
    }

    static Guid ParseId(string id) =>
        Guid.TryParseExact(id, "D", out var g) ? g : throw new ApiException(404, "not_found", "no such session");

    static async Task<StartRequest> ReadBody(HttpContext ctx)
    {
        if (ctx.Request.ContentLength > MaxBody) throw new ApiException(413, "body_too_large", "the body is too large");
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        int n;
        while ((n = await ctx.Request.Body.ReadAsync(buf)) > 0)
        {
            ms.Write(buf, 0, n);
            if (ms.Length > MaxBody) throw new ApiException(413, "body_too_large", "the body is too large");
        }
        try { return JsonSerializer.Deserialize<StartRequest>(ms.ToArray(), Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new ApiException(400, "bad_request", "the body is not valid JSON"); }
    }

    static async Task Fail(HttpContext ctx, ApiException e)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.StatusCode = e.Status;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { error = new { code = e.Code, message = e.Message } }, Json));
    }
}
