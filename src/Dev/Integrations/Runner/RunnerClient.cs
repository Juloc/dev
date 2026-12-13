using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Dev.Integrations.Runner;

/// <summary>The calls the page makes to the werkstatt runner (docs/RUNNER.md). One interface so a test can put a runner in memory.</summary>
public interface IRunnerClient
{
    Task<RunnerReply<string>> HealthAsync(RunnerAccess access, CancellationToken ct);
    Task<RunnerReply<IReadOnlyList<string>>> AccountsAsync(RunnerAccess access, CancellationToken ct);
    Task<RunnerReply<IReadOnlyList<string>>> ProjectsAsync(RunnerAccess access, CancellationToken ct);
    Task<RunnerReply<IReadOnlyList<RunnerSession>>> SessionsAsync(RunnerAccess access, CancellationToken ct);
    Task<RunnerReply<RunnerSession>> StartAsync(RunnerAccess access, StartSessionInput input, CancellationToken ct);
    Task<RunnerReply<RunnerSession>> StopAsync(RunnerAccess access, Guid id, CancellationToken ct);
    Task<RunnerReply<IReadOnlyList<RunnerEvent>>> EventsAsync(RunnerAccess access, Guid id, int after, CancellationToken ct);
    Task<RunnerReply<RunnerWork>> WorkAsync(RunnerAccess access, Guid id, CancellationToken ct);
    /// <summary>Answers one open question with a choice or a free text (the runner checks both again).</summary>
    Task<RunnerReply<bool>> AnswerAsync(RunnerAccess access, Guid id, string questionId, string? choice, string? text, CancellationToken ct);
    /// <summary>One picture of the tool screenshot (png, at most 5 MiB). The run id and the file name come from the work view and are checked again here.</summary>
    Task<RunnerReply<byte[]>> ShotAsync(RunnerAccess access, Guid id, string runId, string file, CancellationToken ct);
    /// <summary>Marks one open install or update request of a session confirmed or declined (the runner refuses one that is not open). It only records the owner's answer; the install itself is a store service.</summary>
    Task<RunnerReply<bool>> SettleRequestAsync(RunnerAccess access, Guid id, string requestId, bool confirm, CancellationToken ct);
    Task<RunnerReply<IReadOnlyList<RunnerTool>>> ToolsAsync(RunnerAccess access, CancellationToken ct);
    Task<RunnerReply<RunnerTool>> UpdateToolAsync(RunnerAccess access, string name, CancellationToken ct);
    Task<RunnerReply<RunnerTool>> RollbackToolAsync(RunnerAccess access, string name, CancellationToken ct);
    Task<RunnerReply<RunnerTool>> SetToolAutoAsync(RunnerAccess access, string name, bool on, CancellationToken ct);
}

/// <summary>
/// The client of the runner. Every call carries <c>Authorization: Bearer &lt;key&gt;</c> and nothing else secret; the key never goes to a log, an exception or an error text. A call has a time limit (5 s), an answer is read only up to 256 KiB
/// (a longer one is an error, never memory), redirects are not followed (the key must never go where a redirect leads), and nothing is thrown for the network, a status or a body: the answer is a <see cref="RunnerReply{T}"/> with a stable code (CODE-04).
/// </summary>
public sealed partial class RunnerClient(IHttpClientFactory factory) : IRunnerClient
{
    public const string ClientName = "runner";
    public const int MaxAnswerBytes = OutboundHttp.MaxAnswerBytes;
    public const int MaxShotBytes = 5 * 1024 * 1024;
    public static readonly TimeSpan Timeout = OutboundHttp.Timeout;
    /// <summary>The limit of the HttpClient itself, a little above <see cref="Timeout"/>.</summary>
    public static readonly TimeSpan TotalTimeout = OutboundHttp.TotalTimeout;

    private static readonly OutboundCodes Codes = new(RunnerCodes.NotSet, RunnerCodes.Offline, RunnerCodes.TooLarge, RunnerCodes.BadAnswer);
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [GeneratedRegex("^[a-z0-9]{1,32}$")]
    private static partial Regex RequestIdText();

    [GeneratedRegex("^[a-z0-9-]{1,40}$")]
    private static partial Regex AppIdText();

    [GeneratedRegex(@"^\d{8}-\d{6}$")]
    private static partial Regex RunIdText();

    [GeneratedRegex(@"^[a-z0-9-]{1,80}\.png$")]
    private static partial Regex ShotFile();

    public async Task<RunnerReply<string>> HealthAsync(RunnerAccess access, CancellationToken ct)
    {
        var (fail, node) = await SendAsync(access, HttpMethod.Get, "/v1/health", null, ct);
        if (fail is not null) return fail.To<string>();
        return node.Field("version").Str() is { } v && node.Field("ok").Flag() ? RunnerReply<string>.Of(v) : RunnerReply<string>.Fail(RunnerCodes.BadAnswer);
    }

    public Task<RunnerReply<IReadOnlyList<string>>> AccountsAsync(RunnerAccess access, CancellationToken ct) => NamesAsync(access, "/v1/accounts", "accounts", ct);

    public Task<RunnerReply<IReadOnlyList<string>>> ProjectsAsync(RunnerAccess access, CancellationToken ct) => NamesAsync(access, "/v1/projects", "projects", ct);

    private async Task<RunnerReply<IReadOnlyList<string>>> NamesAsync(RunnerAccess access, string path, string field, CancellationToken ct)
    {
        var (fail, node) = await SendAsync(access, HttpMethod.Get, path, null, ct);
        if (fail is not null) return fail.To<IReadOnlyList<string>>();
        if (node.Field(field) is not JsonArray array) return RunnerReply<IReadOnlyList<string>>.Fail(RunnerCodes.BadAnswer);
        return RunnerReply<IReadOnlyList<string>>.Of([.. array.Select(JsonRead.Str).OfType<string>().Where(s => s.Length is > 0 and <= 64)]);
    }

    public async Task<RunnerReply<IReadOnlyList<RunnerSession>>> SessionsAsync(RunnerAccess access, CancellationToken ct)
    {
        var (fail, node) = await SendAsync(access, HttpMethod.Get, "/v1/sessions", null, ct);
        if (fail is not null) return fail.To<IReadOnlyList<RunnerSession>>();
        if (node.Field("sessions") is not JsonArray array) return RunnerReply<IReadOnlyList<RunnerSession>>.Fail(RunnerCodes.BadAnswer);
        return RunnerReply<IReadOnlyList<RunnerSession>>.Of([.. array.Select(Session).OfType<RunnerSession>()]);
    }

    public async Task<RunnerReply<RunnerSession>> StartAsync(RunnerAccess access, StartSessionInput input, CancellationToken ct)
    {
        var body = new JsonObject { ["project"] = input.Project, ["account"] = input.Account, ["prompt"] = input.Prompt, ["name"] = input.Name };
        var (fail, node) = await SendAsync(access, HttpMethod.Post, "/v1/sessions", body.ToJsonString(), ct);
        if (fail is not null) return fail.To<RunnerSession>();
        return Session(node) is { } s ? RunnerReply<RunnerSession>.Of(s) : RunnerReply<RunnerSession>.Fail(RunnerCodes.BadAnswer);
    }

    public async Task<RunnerReply<RunnerSession>> StopAsync(RunnerAccess access, Guid id, CancellationToken ct)
    {
        var (fail, node) = await SendAsync(access, HttpMethod.Post, $"/v1/sessions/{id:D}/stop", "{}", ct);
        if (fail is not null) return fail.To<RunnerSession>();
        return Session(node) is { } s ? RunnerReply<RunnerSession>.Of(s) : RunnerReply<RunnerSession>.Fail(RunnerCodes.BadAnswer);
    }

    public async Task<RunnerReply<IReadOnlyList<RunnerEvent>>> EventsAsync(RunnerAccess access, Guid id, int after, CancellationToken ct)
    {
        var (fail, node) = await SendAsync(access, HttpMethod.Get, $"/v1/sessions/{id:D}/events?after={Math.Max(0, after).ToString(CultureInfo.InvariantCulture)}", null, ct);
        if (fail is not null) return fail.To<IReadOnlyList<RunnerEvent>>();
        if (node.Field("events") is not JsonArray array) return RunnerReply<IReadOnlyList<RunnerEvent>>.Fail(RunnerCodes.BadAnswer);
        var list = new List<RunnerEvent>();
        var last = Math.Max(0, after);      // the runner numbers an event by its place (1, 2, ...): every number is above the one asked for, and they rise
        foreach (var e in array)
            if (e is JsonObject && e.Field("n").Long() is { } n)
            {
                if (n <= last || n > int.MaxValue) return RunnerReply<IReadOnlyList<RunnerEvent>>.Fail(RunnerCodes.BadAnswer);
                last = (int)n;
                list.Add(new RunnerEvent((int)n, Date(e.Field("time")), e.Field("event").Str() ?? "", e.Field("tool").Str(), e.Field("text").Str() ?? ""));
            }
        return RunnerReply<IReadOnlyList<RunnerEvent>>.Of(list);
    }

    public async Task<RunnerReply<RunnerWork>> WorkAsync(RunnerAccess access, Guid id, CancellationToken ct)
    {
        var (fail, node) = await SendAsync(access, HttpMethod.Get, $"/v1/sessions/{id:D}/work", null, ct);
        if (fail is not null) return fail.To<RunnerWork>();
        if (node.Field("plan") is not JsonArray plan || node.Field("questions") is not JsonArray questions) return RunnerReply<RunnerWork>.Fail(RunnerCodes.BadAnswer);
        var steps = plan.Select(p => p.Field("id").Str() is { } sid ? new RunnerStep(sid, p.Field("title").Str() ?? "", p.Field("state").Str() ?? "waiting", p.Field("note").Str() ?? "") : null).OfType<RunnerStep>().ToList();
        var open = questions.Select(q => q.Field("id").Str() is { } qid
            ? new RunnerQuestion(qid, q.Field("text").Str() ?? "", Strings(q.Field("choices")), q.Field("recommended").Str(), q.Field("mode").Str() ?? "plain", Date(q.Field("asked")))
            : null).OfType<RunnerQuestion>().ToList();
        var checks = Items(node.Field("checks")).Select(c => c is not JsonObject ? null
            : new RunnerCheck(Date(c.Field("time")), c.Field("green").Flag(), c.Field("seconds").Int(), c.Field("full").Flag(), c.Field("timedOut").Flag(), Strings(c.Field("lines")))).OfType<RunnerCheck>().ToList();
        var shots = Items(node.Field("shots")).Select(x => x.Field("id").Str() is { } sid && RunIdText().IsMatch(sid)
            ? new RunnerShot(sid, Date(x.Field("time")), x.Field("ok").Flag(), x.Field("error").Str(), [.. Strings(x.Field("files")).Where(n => ShotFile().IsMatch(n))]) : null).OfType<RunnerShot>().ToList();
        var versions = Items(node.Field("versions")).Select(v => v.Field("hash").Str() is { } h
            ? new RunnerVersion(Date(v.Field("time")), h, v.Field("message").Str() ?? "", v.Field("branch").Str() ?? "") : null).OfType<RunnerVersion>().ToList();
        var requests = Items(node.Field("requests")).Select(x => x.Field("id").Str() is { } rid && RequestIdText().IsMatch(rid) && x.Field("kind").Str() is "install" or "update" && x.Field("app").Str() is { } app && AppIdText().IsMatch(app) && x.Field("state").Str() is "open" or "confirmed" or "declined"
            ? new RunnerInstallRequest(rid, x.Field("kind").Str()!, app, Date(x.Field("asked")), x.Field("state").Str()!) : null).OfType<RunnerInstallRequest>().ToList();
        return RunnerReply<RunnerWork>.Of(new RunnerWork(steps, node.Field("live").Field("text").Str() ?? "", Date(node.Field("live").Field("time")), open, checks, versions, shots, requests));
    }

    public async Task<RunnerReply<bool>> AnswerAsync(RunnerAccess access, Guid id, string questionId, string? choice, string? text, CancellationToken ct)
    {
        var body = new JsonObject { ["questionId"] = questionId, ["choice"] = choice, ["text"] = text };
        var (fail, node) = await SendAsync(access, HttpMethod.Post, $"/v1/sessions/{id:D}/answers", body.ToJsonString(), ct);
        if (fail is not null) return fail.To<bool>();
        return node.Field("ok").Flag() ? RunnerReply<bool>.Of(true) : RunnerReply<bool>.Fail(RunnerCodes.BadAnswer);
    }

    public async Task<RunnerReply<bool>> SettleRequestAsync(RunnerAccess access, Guid id, string requestId, bool confirm, CancellationToken ct)
    {
        if (!RequestIdText().IsMatch(requestId)) return RunnerReply<bool>.Fail(RunnerCodes.NotSet);
        var state = confirm ? "confirmed" : "declined";
        var body = new JsonObject { ["state"] = state };
        var (fail, node) = await SendAsync(access, HttpMethod.Post, $"/v1/sessions/{id:D}/requests/{requestId}", body.ToJsonString(), ct);
        if (fail is not null) return fail.To<bool>();
        // the runner answers the request it settled: it must be this one, in the state asked for (any other 2xx JSON is not a success)
        return node.Field("state").Str() == state && (node.Field("id") is null || node.Field("id").Str() == requestId) ? RunnerReply<bool>.Of(true) : RunnerReply<bool>.Fail(RunnerCodes.BadAnswer);
    }

    public async Task<RunnerReply<byte[]>> ShotAsync(RunnerAccess access, Guid id, string runId, string file, CancellationToken ct)
    {
        if (!RunIdText().IsMatch(runId) || !ShotFile().IsMatch(file)) return RunnerReply<byte[]>.Fail(RunnerCodes.NotSet);
        var (fail, bytes) = await OutboundHttp.BytesAsync(factory, ClientName, Codes, access.BaseUrl, access.Key, $"/v1/sessions/{id:D}/shots/{runId}/{file}", MaxShotBytes, Map, ct);
        if (fail is not null) return fail.To<byte[]>();
        return bytes is { Length: > 8 } && bytes.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature) ? RunnerReply<byte[]>.Of(bytes) : RunnerReply<byte[]>.Fail(RunnerCodes.BadAnswer);
    }

    private static IEnumerable<JsonNode?> Items(JsonNode? n) => n is JsonArray a ? a : [];

    private static List<string> Strings(JsonNode? n) => [.. Items(n).Select(JsonRead.Str).OfType<string>()];

    /// <summary>One call: the failure (null when it worked) and the answer, a JSON object. Never throws for the network, a status or a body; a cancellation by the caller is rethrown.</summary>
    private Task<(Failure? Fail, JsonObject? Body)> SendAsync(RunnerAccess access, HttpMethod method, string path, string? json, CancellationToken ct) =>
        OutboundHttp.JsonAsync(factory, ClientName, Codes, access.BaseUrl, access.Key, method, path, json, Map, ct);

    /// <summary>What a status and a code of the runner mean here. The message of the runner is never passed on, only its short code.</summary>
    internal static Failure Map(int status, JsonNode? body)
    {
        var detail = OutboundHttp.ErrorCode(body);
        return status switch
        {
            401 or 403 => new Failure(RunnerCodes.Denied, detail),
            >= 500 => new Failure(RunnerCodes.Offline, detail),
            _ => new Failure(RunnerCodes.Refused, detail),
        };
    }

    /// <summary>A header value of ours: printable ASCII only, so nothing can add a line to the request.</summary>
    internal static bool HeaderValueOk(string value) => OutboundHttp.HeaderValueOk(value);

    private static RunnerSession? Session(JsonNode? n) =>
        Guid.TryParse(n.Field("id").Str(), out var id)
            ? new RunnerSession(id, n.Field("project").Str() ?? "", n.Field("account").Str() ?? "", n.Field("name").Str() ?? "", n.Field("state").Str() ?? "stopped", Date(n.Field("started")), Date(n.Field("lastEvent")), n.Field("lastText").Str() ?? "")
            : null;

    private static DateTimeOffset? Date(JsonNode? n) => n.Str() is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}

/// <summary>Types a shared failure as a reply of the runner client.</summary>
internal static class RunnerFailureExtensions
{
    public static RunnerReply<T> To<T>(this Failure f) => RunnerReply<T>.Fail(f.Code, f.Detail);
}
