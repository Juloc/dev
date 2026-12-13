using System.Reflection;
using System.Text.Json;

namespace Dev.Runner;

/// <summary>The page link: HTTP and JSON under /v1/, every request with the bearer key.</summary>
public static class RunnerApp
{
    public const int MaxBody = 16 * 1024;
    public const int MinWait = 1, MaxWait = 25;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Version => typeof(RunnerApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";

    public static WebApplication Build(RunnerConfig config, string hookCommandPrefix, string listenUrl, Tools.ToolsConfig? toolsConfig = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(listenUrl);
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = MaxBody);
        builder.Logging.ClearProviders();
        // the coding tools (docs/RUNNER.md, Tools); the nightly timer is started by RunnerProgram, not here
        builder.Services.AddSingleton(new Tools.ToolManager(
            toolsConfig ?? Tools.ToolsConfig.FromEnvironment(Environment.GetEnvironmentVariable, config.StateDir, [Environment.ProcessPath ?? "Dev.Runner"]),
            Tools.ToolManager.CreateHttpClient(), TimeProvider.System));
        var app = builder.Build();
        var sessions = new SessionService(config, new Tmux(config), hookCommandPrefix, TimeProvider.System);
        // claude reaches the MCP endpoint over loopback and the port this runner really listens on
        sessions.McpBaseUrl = () => "http://127.0.0.1:" + new Uri(app.Urls.First()).Port;
        sessions.RestoreTokens();

        app.Use(async (ctx, next) =>
        {
            try
            {
                if (ctx.Request.Path.StartsWithSegments("/mcp"))
                {
                    await Mcp(ctx, sessions);
                    return;
                }
                if (ctx.Request.Path.StartsWithSegments("/hook"))
                {
                    await Hook(ctx, sessions, config.StateDir);
                    return;
                }
                if (!KeyCheck.Matches(ctx.Request.Headers.Authorization, config.KeySha256))
                    throw new ApiException(401, "unauthorized", "the key is missing or wrong");
                await next();
            }
            catch (ApiException e) { await Fail(ctx, e); }
            catch (BadHttpRequestException) { await Fail(ctx, new ApiException(413, "body_too_large", "the body is too large")); }
            catch (Exception) when (!ctx.Response.HasStarted) { await Fail(ctx, new ApiException(500, "internal", "the runner failed")); }
        });

        Tools.ToolRoutes.Map(app, app.Services.GetRequiredService<Tools.ToolManager>());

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
        // ?after=<rev>&wait=<seconds>: answers at once when the revision is above `after`; else waits for a change (at most `wait` seconds, 1 to 25) and answers the current view
        app.MapGet("/v1/sessions/{id}/work", async (HttpContext ctx, string id, long? after, int? wait) =>
        {
            var gid = ParseId(id);
            sessions.Events(gid, int.MaxValue);   // 404 for a session that does not exist
            if (wait is { } w && w is < MinWait or > MaxWait) throw new ApiException(400, "invalid_wait", $"wait must be {MinWait} to {MaxWait} seconds");
            try { return Results.Json(await sessions.Work.For(gid).WaitView(after ?? -1, TimeSpan.FromSeconds(wait ?? 0), ctx.RequestAborted), Json); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }   // the caller went away
        });
        app.MapGet("/v1/sessions/{id}/shots/{runId}/{file}", (string id, string runId, string file) =>
        {
            var path = ShotTools.Resolve(config.StateDir, ParseId(id), runId, file) ?? throw new ApiException(404, "not_found", "no such picture");
            return Results.File(path, "image/png");
        });
        app.MapPost("/v1/sessions/{id}/answers", async (HttpContext ctx, string id) =>
        {
            var gid = ParseId(id);
            sessions.Events(gid, int.MaxValue);
            var req = await ReadBody<AnswerRequest>(ctx);
            sessions.Work.For(gid).Answer(req.QuestionId, req.Choice, req.Text);
            return Results.Json(new { ok = true }, Json);
        });
        app.MapPost("/v1/sessions/{id}/requests/{requestId}", async (HttpContext ctx, string id, string requestId) =>
        {
            var gid = ParseId(id);
            sessions.Events(gid, int.MaxValue);
            var req = await ReadBody<SettleRequest>(ctx);
            return Results.Json(sessions.Work.For(gid).Settle(requestId, req.State), Json);
        });
        return app;
    }

    /// <summary>POST /mcp/{session}: only from this machine, only with that session's token. Every refusal is a bare status, nothing that tells which part was wrong.</summary>
    static async Task Mcp(HttpContext ctx, SessionService sessions)
    {
        var segments = ctx.Request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (!Dev.Runner.Mcp.IsLocal(ctx.Connection.RemoteIpAddress)) { ctx.Response.StatusCode = 403; return; }
        if (segments.Length != 2 || !Guid.TryParseExact(segments[1], "D", out var id)
            || !sessions.Tokens.Matches(id, (string?)ctx.Request.Headers.Authorization))
        { ctx.Response.StatusCode = 401; return; }
        if (!HttpMethods.IsPost(ctx.Request.Method)) { ctx.Response.StatusCode = 405; return; }
        var limit = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = Dev.Runner.Mcp.MaxBody;
        var body = await ReadAll(ctx, Dev.Runner.Mcp.MaxBody);
        var answer = await Dev.Runner.Mcp.Handle(body, sessions.Work.For(id), ctx.RequestAborted);
        if (answer is null) { ctx.Response.StatusCode = 202; return; }
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(answer);
    }

    /// <summary>POST /hook/{session}: the SDK engine posts the same hook JSON the claude hooks read. Same rules as /mcp (loopback, the session's token, bare statuses); the body becomes one event line.</summary>
    static async Task Hook(HttpContext ctx, SessionService sessions, string stateDir)
    {
        var segments = ctx.Request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (!Dev.Runner.Mcp.IsLocal(ctx.Connection.RemoteIpAddress)) { ctx.Response.StatusCode = 403; return; }
        if (segments.Length != 2 || !Guid.TryParseExact(segments[1], "D", out var id)
            || !sessions.Tokens.Matches(id, (string?)ctx.Request.Headers.Authorization))
        { ctx.Response.StatusCode = 401; return; }
        if (!HttpMethods.IsPost(ctx.Request.Method)) { ctx.Response.StatusCode = 405; return; }
        var body = await ReadAll(ctx, MaxBody);
        HookRecorder.Append(stateDir, id, HookRecorder.BuildLine(body, DateTimeOffset.UtcNow));
        ctx.Response.StatusCode = 204;
    }

    static Guid ParseId(string id) =>
        Guid.TryParseExact(id, "D", out var g) ? g : throw new ApiException(404, "not_found", "no such session");

    static Task<StartRequest> ReadBody(HttpContext ctx) => ReadBody<StartRequest>(ctx);

    static async Task<T> ReadBody<T>(HttpContext ctx)
    {
        var text = await ReadAll(ctx, MaxBody);
        try { return JsonSerializer.Deserialize<T>(text, Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new ApiException(400, "bad_request", "the body is not valid JSON"); }
    }

    static async Task<string> ReadAll(HttpContext ctx, int max)
    {
        if (ctx.Request.ContentLength > max) throw new ApiException(413, "body_too_large", "the body is too large");
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        int n;
        while ((n = await ctx.Request.Body.ReadAsync(buf)) > 0)
        {
            ms.Write(buf, 0, n);
            if (ms.Length > max) throw new ApiException(413, "body_too_large", "the body is too large");
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    static async Task Fail(HttpContext ctx, ApiException e)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.StatusCode = e.Status;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { error = new { code = e.Code, message = e.Message } }, Json));
    }
}
