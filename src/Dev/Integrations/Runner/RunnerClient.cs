using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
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
    /// <summary>The work view. With <paramref name="after"/> and <paramref name="waitSeconds"/> (1 to 25) the runner holds the answer until its revision is above <paramref name="after"/> or the time is up; such a call has a limit of waitSeconds + 5 s.</summary>
    Task<RunnerReply<RunnerWork>> WorkAsync(RunnerAccess access, Guid id, long? after = null, int waitSeconds = 0, CancellationToken ct = default);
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
    public const int MaxAnswerBytes = 256 * 1024;
    public const int MaxShotBytes = 5 * 1024 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    /// <summary>The limit of the HttpClient itself, a little above <see cref="Timeout"/>.</summary>
    public static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(40);   // above the longest call (a wait of 25 s + 5 s); every call has its own limit below

    [GeneratedRegex(@"^[a-z0-9_.-]{1,40}$")]
    private static partial Regex CodeText();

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
        return Text(node?["version"]) is { } v && node?["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var b) && b ? RunnerReply<string>.Of(v) : RunnerReply<string>.Fail(RunnerCodes.BadAnswer);
    }

    public Task<RunnerReply<IReadOnlyList<string>>> AccountsAsync(RunnerAccess access, CancellationToken ct) => NamesAsync(access, "/v1/accounts", "accounts", ct);

    public Task<RunnerReply<IReadOnlyList<string>>> ProjectsAsync(RunnerAccess access, CancellationToken ct) => NamesAsync(access, "/v1/projects", "projects", ct);

    private async Task<RunnerReply<IReadOnlyList<string>>> NamesAsync(RunnerAccess access, string path, string field, CancellationToken ct)
    {
        var (fail, node) = await SendAsync(access, HttpMethod.Get, path, null, ct);
        if (fail is not null) return fail.To<IReadOnlyList<string>>();
        if (node?[field] is not JsonArray array) return RunnerReply<IReadOnlyList<string>>.Fail(RunnerCodes.BadAnswer);
        return RunnerReply<IReadOnlyList<string>>.Of([.. array.Select(Text).OfType<string>().Where(s => s.Length is > 0 and <= 64)]);
    }

    public async Task<RunnerReply<IReadOnlyList<RunnerSession>>> SessionsAsync(RunnerAccess access, CancellationToken ct)
    {
        var (fail, node) = await SendAsync(access, HttpMethod.Get, "/v1/sessions", null, ct);
        if (fail is not null) return fail.To<IReadOnlyList<RunnerSession>>();
        if (node?["sessions"] is not JsonArray array) return RunnerReply<IReadOnlyList<RunnerSession>>.Fail(RunnerCodes.BadAnswer);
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
        if (node?["events"] is not JsonArray array) return RunnerReply<IReadOnlyList<RunnerEvent>>.Fail(RunnerCodes.BadAnswer);
        var list = new List<RunnerEvent>();
        var last = Math.Max(0, after);      // the runner numbers an event by its place (1, 2, ...): every number is above the one asked for, and they rise
        foreach (var e in array)
            if (e is not null && Number(e["n"]) is { } n)
            {
                if (n <= last || n > int.MaxValue) return RunnerReply<IReadOnlyList<RunnerEvent>>.Fail(RunnerCodes.BadAnswer);
                last = (int)n;
                list.Add(new RunnerEvent((int)n, Date(e["time"]), Text(e["event"]) ?? "", Text(e["tool"]), Text(e["text"]) ?? ""));
            }
        return RunnerReply<IReadOnlyList<RunnerEvent>>.Of(list);
    }

    public const int MaxWaitSeconds = 25;

    public async Task<RunnerReply<RunnerWork>> WorkAsync(RunnerAccess access, Guid id, long? after = null, int waitSeconds = 0, CancellationToken ct = default)
    {
        var wait = Math.Clamp(waitSeconds, 0, MaxWaitSeconds);
        var query = wait > 0 ? $"?after={Math.Max(-1, after ?? -1).ToString(CultureInfo.InvariantCulture)}&wait={wait.ToString(CultureInfo.InvariantCulture)}" : after is { } a ? $"?after={Math.Max(-1, a).ToString(CultureInfo.InvariantCulture)}" : "";
        var (fail, node) = await SendAsync(access, HttpMethod.Get, $"/v1/sessions/{id:D}/work{query}", null, ct, wait > 0 ? Timeout + TimeSpan.FromSeconds(wait) : null);
        if (fail is not null) return fail.To<RunnerWork>();
        if (node?["plan"] is not JsonArray plan || node["questions"] is not JsonArray questions) return RunnerReply<RunnerWork>.Fail(RunnerCodes.BadAnswer);
        var steps = plan.Select(p => p is not null && Text(p["id"]) is { } sid ? new RunnerStep(sid, Text(p["title"]) ?? "", Text(p["state"]) ?? "waiting", Text(p["note"]) ?? "") : null).OfType<RunnerStep>().ToList();
        var open = questions.Select(q => q is not null && Text(q["id"]) is { } qid
            ? new RunnerQuestion(qid, Text(q["text"]) ?? "", q["choices"] is JsonArray c ? [.. c.Select(Text).OfType<string>()] : [], Text(q["recommended"]), Text(q["mode"]) ?? "plain", Date(q["asked"]))
            : null).OfType<RunnerQuestion>().ToList();
        var checks = (node["checks"] as JsonArray ?? []).Select(c => c is null ? null
            : new RunnerCheck(Date(c["time"]), Flag(c["green"]), Int(c["seconds"]), Flag(c["full"]), Flag(c["timedOut"]), c["lines"] is JsonArray l ? [.. l.Select(Text).OfType<string>()] : [])).OfType<RunnerCheck>().ToList();
        var shots = (node["shots"] as JsonArray ?? []).Select(x => x is not null && Text(x["id"]) is { } sid && RunIdText().IsMatch(sid)
            ? new RunnerShot(sid, Date(x["time"]), Flag(x["ok"]), Text(x["error"]), x["files"] is JsonArray f ? [.. f.Select(Text).OfType<string>().Where(n => ShotFile().IsMatch(n))] : []) : null).OfType<RunnerShot>().ToList();
        var versions = (node["versions"] as JsonArray ?? []).Select(v => v is not null && Text(v["hash"]) is { } h
            ? new RunnerVersion(Date(v["time"]), h, Text(v["message"]) ?? "", Text(v["branch"]) ?? "") : null).OfType<RunnerVersion>().ToList();
        var requests = (node["requests"] as JsonArray ?? []).Select(x => x is not null && Text(x["id"]) is { } rid && RequestIdText().IsMatch(rid) && Text(x["kind"]) is "install" or "update" && Text(x["app"]) is { } app && AppIdText().IsMatch(app) && Text(x["state"]) is "open" or "confirmed" or "declined"
            ? new RunnerInstallRequest(rid, Text(x["kind"])!, app, Date(x["asked"]), Text(x["state"])!) : null).OfType<RunnerInstallRequest>().ToList();
        return RunnerReply<RunnerWork>.Of(new RunnerWork(steps, Text(node["live"]?["text"]) ?? "", Date(node["live"]?["time"]), open, checks, versions, shots, requests, Number(node["rev"]) ?? 0));
    }

    public async Task<RunnerReply<bool>> AnswerAsync(RunnerAccess access, Guid id, string questionId, string? choice, string? text, CancellationToken ct)
    {
        var body = new JsonObject { ["questionId"] = questionId, ["choice"] = choice, ["text"] = text };
        var (fail, node) = await SendAsync(access, HttpMethod.Post, $"/v1/sessions/{id:D}/answers", body.ToJsonString(), ct);
        if (fail is not null) return fail.To<bool>();
        return node?["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var b) && b ? RunnerReply<bool>.Of(true) : RunnerReply<bool>.Fail(RunnerCodes.BadAnswer);
    }

    public async Task<RunnerReply<bool>> SettleRequestAsync(RunnerAccess access, Guid id, string requestId, bool confirm, CancellationToken ct)
    {
        if (!RequestIdText().IsMatch(requestId)) return RunnerReply<bool>.Fail(RunnerCodes.NotSet);
        var body = new JsonObject { ["state"] = confirm ? "confirmed" : "declined" };
        var (fail, node) = await SendAsync(access, HttpMethod.Post, $"/v1/sessions/{id:D}/requests/{requestId}", body.ToJsonString(), ct);
        if (fail is not null) return fail.To<bool>();
        return node is not null ? RunnerReply<bool>.Of(true) : RunnerReply<bool>.Fail(RunnerCodes.BadAnswer);
    }

    public async Task<RunnerReply<byte[]>> ShotAsync(RunnerAccess access, Guid id, string runId, string file, CancellationToken ct)
    {
        if (!RunIdText().IsMatch(runId) || !ShotFile().IsMatch(file) || !Uri.TryCreate(access.BaseUrl.TrimEnd('/') + $"/v1/sessions/{id:D}/shots/{runId}/{file}", UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || !HeaderValueOk(access.Key))
            return RunnerReply<byte[]>.Fail(RunnerCodes.NotSet);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.Key);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout);
        try
        {
            using var response = await factory.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!response.IsSuccessStatusCode) return RunnerReply<byte[]>.Fail(Map((int)response.StatusCode, null).Code);
            if (response.Content.Headers.ContentLength is > 0 and var declared && declared > MaxShotBytes) return RunnerReply<byte[]>.Fail(RunnerCodes.TooLarge);
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            using var memory = new MemoryStream();
            var buffer = new byte[8192];
            int n;
            while ((n = await stream.ReadAsync(buffer, limit.Token)) > 0)
            {
                if (memory.Length + n > MaxShotBytes) return RunnerReply<byte[]>.Fail(RunnerCodes.TooLarge);
                memory.Write(buffer, 0, n);
            }
            return memory.Length == 0 ? RunnerReply<byte[]>.Fail(RunnerCodes.BadAnswer) : RunnerReply<byte[]>.Of(memory.ToArray());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return RunnerReply<byte[]>.Fail(RunnerCodes.Offline, "timeout"); }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException) { return RunnerReply<byte[]>.Fail(RunnerCodes.Offline, "unreachable"); }
    }

    static bool Flag(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    static int Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;

    /// <summary>Why a call failed, before it is typed for the caller.</summary>
    internal sealed record Failed(string Code, string? Detail)
    {
        public RunnerReply<T> To<T>() => RunnerReply<T>.Fail(Code, Detail);
    }

    /// <summary>One call: the failure (null when it worked) and the answer's JSON. Never throws for the network, a status or a body; a cancellation by the caller is rethrown.</summary>
    private async Task<(Failed? Fail, JsonNode? Body)> SendAsync(RunnerAccess access, HttpMethod method, string path, string? json, CancellationToken ct, TimeSpan? limitTime = null)
    {
        if (!Uri.TryCreate(access.BaseUrl.TrimEnd('/') + path, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !HeaderValueOk(access.Key))
            return (new Failed(RunnerCodes.NotSet, null), null);
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.Key);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(limitTime ?? Timeout);
        try
        {
            using var response = await factory.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            var text = await ReadBoundedAsync(response.Content, MaxAnswerBytes, limit.Token);
            if (text is null) return (new Failed(RunnerCodes.TooLarge, null), null);
            JsonNode? node = null;
            if (text.Length > 0)
            {
                try { node = JsonNode.Parse(text); }
                catch (JsonException) { return (new Failed(RunnerCodes.BadAnswer, null), null); }
            }
            return response.IsSuccessStatusCode ? (null, node) : (Map((int)response.StatusCode, node), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (new Failed(RunnerCodes.Offline, "timeout"), null); }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException) { return (new Failed(RunnerCodes.Offline, "unreachable"), null); }
    }

    /// <summary>The body as text, or null when it is longer than <paramref name="max"/> bytes (read piece by piece, so a long or endless answer is never held).</summary>
    internal static async Task<string?> ReadBoundedAsync(HttpContent content, int max, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > 0 and var declared && declared > max) return null;
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        int n;
        while ((n = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (memory.Length + n > max) return null;
            memory.Write(buffer, 0, n);
        }
        return Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
    }

    /// <summary>What a status and a code of the runner mean here. The message of the runner is never passed on, only its short code.</summary>
    internal static Failed Map(int status, JsonNode? body)
    {
        var code = Text(body?["error"]?["code"]);
        var detail = code is not null && CodeText().IsMatch(code) ? code : null;
        return status switch
        {
            401 or 403 => new Failed(RunnerCodes.Denied, detail),
            >= 500 => new Failed(RunnerCodes.Offline, detail),
            _ => new Failed(RunnerCodes.Refused, detail),
        };
    }

    /// <summary>A header value of ours: printable ASCII only, so nothing can add a line to the request.</summary>
    internal static bool HeaderValueOk(string value) => value.Length is > 0 and <= 512 && value.All(c => c is >= ' ' and <= '~');

    private static RunnerSession? Session(JsonNode? n) =>
        n is not null && Guid.TryParse(Text(n["id"]), out var id)
            ? new RunnerSession(id, Text(n["project"]) ?? "", Text(n["account"]) ?? "", Text(n["name"]) ?? "", Text(n["state"]) ?? "stopped", Date(n["started"]), Date(n["lastEvent"]), Text(n["lastText"]) ?? "")
            : null;

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static long? Number(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : null;

    private static DateTimeOffset? Date(JsonNode? n) => Text(n) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}
