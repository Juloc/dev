using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dev.Runner;

/// <summary>
/// The tokens of the MCP endpoint: one per session, made when the session starts (32 random bytes), written only into that session's --mcp-config file and never logged.
/// Only the SHA-256 is kept in memory; a check hashes the given token and compares in constant time (like <see cref="KeyCheck"/>). No cryptography of our own (C-13).
/// </summary>
public sealed class McpTokens(string stateDir)
{
    readonly ConcurrentDictionary<Guid, byte[]> _hashes = new();
    public string ConfigPath(Guid id) => Path.Combine(stateDir, "mcp", id.ToString("D") + ".json");

    public string Issue(Guid id)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        _hashes[id] = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return token;
    }

    public void Revoke(Guid id) => _hashes.TryRemove(id, out _);

    public bool Matches(Guid id, string? authorizationHeader)
    {
        const string prefix = "Bearer ";
        var got = SHA256.HashData(Encoding.UTF8.GetBytes(authorizationHeader is not null && authorizationHeader.StartsWith(prefix, StringComparison.Ordinal) ? authorizationHeader[prefix.Length..] : ""));
        var known = _hashes.TryGetValue(id, out var want);
        // an unknown session is compared against zeros, so the time does not tell whether the session exists
        var ok = CryptographicOperations.FixedTimeEquals(got, want ?? new byte[32]);
        return known && ok && authorizationHeader is not null && authorizationHeader.StartsWith(prefix, StringComparison.Ordinal);
    }

    /// <summary>After a restart of the runner: takes the tokens of the sessions' config files again (so a running claude keeps its access). Only the hash is kept.</summary>
    public void Load(IEnumerable<Guid> liveSessions)
    {
        foreach (var id in liveSessions)
        {
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(ConfigPath(id)));
                var header = node?["mcpServers"]?["werkstatt"]?["headers"]?["Authorization"]?.GetValue<string>();
                if (header is { } h && h.StartsWith("Bearer ", StringComparison.Ordinal))
                    _hashes[id] = SHA256.HashData(Encoding.UTF8.GetBytes(h["Bearer ".Length..]));
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The --mcp-config file: only this session's endpoint with its token. Readable by the owner only.</summary>
    public string WriteConfig(Guid id, string mcpBaseUrl, string token)
    {
        var path = ConfigPath(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["werkstatt"] = new { type = "http", url = $"{mcpBaseUrl.TrimEnd('/')}/mcp/{id:D}", headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token } },
            },
        }, new JsonSerializerOptions { WriteIndented = true });
        // the runner runs in the Dev Linux only; the file is created readable by its owner only, before the token is written
        File.WriteAllBytes(path, []);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(path, json);
        return path;
    }
}

/// <summary>The MCP server "werkstatt": JSON-RPC 2.0 over streamable HTTP (one POST, one JSON answer), written by hand. Methods: initialize, tools/list, tools/call (and the notification "notifications/initialized").</summary>
public static class Mcp
{
    public const int MaxBody = 64 * 1024;
    public const string ServerName = "werkstatt";
    static readonly string[] Protocols = ["2025-06-18", "2025-03-26", "2024-11-05"];
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool IsLocal(IPAddress? remote) => remote is not null && IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote);

    /// <summary>Handles one request body. Returns the JSON to send, or null for a notification (answered with 202).</summary>
    public static async Task<string?> Handle(string body, SessionWork work, CancellationToken ct)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(body); }
        catch (JsonException) { return Error(null, -32700, "parse error"); }
        if (root is not JsonObject req) return Error(null, -32600, "a single request object is expected");
        var hasId = req.ContainsKey("id");
        var id = req["id"] is JsonValue v && (v.TryGetValue<string>(out _) || v.TryGetValue<long>(out _)) ? req["id"]!.DeepClone() : null;
        if (hasId && id is null) return Error(null, -32600, "the id must be a string or a number");
        if (req["jsonrpc"]?.GetValue<string>() != "2.0" || req["method"] is not JsonValue mv || !mv.TryGetValue<string>(out var method))
            return Error(id, -32600, "not a JSON-RPC 2.0 request");
        if (!hasId) return null;   // a notification, such as notifications/initialized: nothing to answer
        var p = req["params"] as JsonObject;
        switch (method)
        {
            case "initialize":
                var asked = p?["protocolVersion"] is JsonValue pv && pv.TryGetValue<string>(out var s) ? s : null;
                return Result(id, new JsonObject
                {
                    ["protocolVersion"] = asked is not null && Protocols.Contains(asked) ? asked : Protocols[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["version"] = RunnerApp.Version },
                });
            case "ping": return Result(id, new JsonObject());
            case "tools/list": return Result(id, new JsonObject { ["tools"] = Tools() });
            case "tools/call":
                var name = p?["name"] is JsonValue nv && nv.TryGetValue<string>(out var n) ? n : null;
                if (name is null || !ToolNames.Contains(name)) return Error(id, -32602, "unknown tool");
                try { return Result(id, Text(await Call(name, p!["arguments"] as JsonObject, work, ct), false)); }
                catch (ApiException e) { return Result(id, Text(e.Message, true)); }
                catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return Result(id, Text("the arguments are not valid", true)); }
            default: return Error(id, -32601, "method not found");
        }
    }

    static readonly string[] ToolNames = ["ask", "plan_set", "step_update", "progress", "check_run", "version_save", "kit_lookup", "rule_lookup", "screenshot", "install_request", "update_request"];

    static async Task<string> Call(string tool, JsonObject? a, SessionWork work, CancellationToken ct)
    {
        a ??= [];
        switch (tool)
        {
            case "plan_set":
                var steps = a["steps"]?.Deserialize<List<PlanStepInput>>(Json);
                work.SetPlan(Validation.Plan(steps));
                return "plan saved";
            case "step_update":
                work.UpdateStep(Validation.Id(Str(a, "id"), "the step id"), Validation.StepState(Str(a, "state")), Validation.Note(Str(a, "note")));
                return "step updated";
            case "progress":
                work.Progress(Validation.Progress(Str(a, "text")));
                return "ok";
            case "check_run":
                var run = await work.CheckRunAsync(a["full"] is JsonValue fv && fv.TryGetValue<bool>(out var full) && full, ct);
                return JsonSerializer.Serialize(new { result = run.Green ? "green" : "red", seconds = run.Seconds, timedOut = run.TimedOut, lines = run.Lines, log = run.Log }, Json);
            case "version_save":
                var ver = await work.VersionSaveAsync(Str(a, "message"));
                return JsonSerializer.Serialize(new { hash = ver.Hash, branch = ver.Branch }, Json);
            case "screenshot":
                var pages = a["pages"]?.Deserialize<List<ShotPage>>(Json);
                var shot = await work.ShotAsync(pages, ct);
                return shot.Ok ? "ok: " + string.Join(", ", shot.Files) + $" (run {shot.Id})" : "failed: " + shot.Error;
            case "install_request":
            case "update_request":
                var req = work.Request(tool == "install_request" ? "install" : "update", Str(a, "app"));
                return $"asked the owner; nothing happens until he confirms on the page (request {req.Id})";
            case "kit_lookup": return work.KitLookup(Str(a, "part"));
            case "rule_lookup": return work.RuleLookup(Str(a, "id"));
            default:
                var mode = Validation.Mode(Str(a, "mode"));
                var qs = Validation.Questions(a["questions"]?.Deserialize<List<QuestionInput>>(Json), mode);
                var r = await work.Ask(qs, ct);
                return JsonSerializer.Serialize(new { timedOut = r.TimedOut, answers = r.Answers.Select(x => new { id = x.Id, answer = x.Answer }) }, Json);
        }
    }

    static string? Str(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    static JsonObject Text(string text, bool isError) =>
        new() { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }), ["isError"] = isError };

    static string Result(JsonNode? id, JsonNode result) => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString();

    static string Error(JsonNode? id, int code, string message) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }.ToJsonString();

    static JsonObject Schema(JsonObject props, params string[] required) =>
        new() { ["type"] = "object", ["properties"] = props, ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()) };

    static JsonObject Prop(string type, string description) => new() { ["type"] = type, ["description"] = description };

    static JsonArray Tools() => new(
        Tool("plan_set", "Write the plan: the steps of the work, in order. Replaces the old plan; every step starts as waiting.",
            Schema(new JsonObject
            {
                ["steps"] = new JsonObject
                {
                    ["type"] = "array", ["maxItems"] = Validation.MaxSteps,
                    ["items"] = Schema(new JsonObject { ["id"] = Prop("string", "short id: a-z, 0-9, - and _, at most 32"), ["title"] = Prop("string", $"at most {Validation.MaxStepTitle} characters") }, "id", "title"),
                },
            }, "steps")),
        Tool("step_update", "Move one step of the plan: waiting, running, check, done or red.",
            Schema(new JsonObject
            {
                ["id"] = Prop("string", "the step id from plan_set"),
                ["state"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(Validation.StepStates.Select(x => (JsonNode)x).ToArray()) },
                ["note"] = Prop("string", $"optional, one line, at most {Validation.MaxNote} characters"),
            }, "id", "state")),
        Tool("progress", $"One short line of what you do now (cut after {Validation.MaxProgress} characters). The page shows it under the running step.",
            Schema(new JsonObject { ["text"] = Prop("string", "one line") }, "text")),
        Tool("check_run", "Run the project's check (base/tools/check.sh --quick, through the queue) and wait. Gives {result: green or red, seconds, lines (only the failing lines and the last 10), log}. One check at a time; at most 30 minutes.",
            Schema(new JsonObject { ["full"] = Prop("boolean", "true: the full check, with the walkthrough (without --quick)") })),
        Tool("version_save", $"Save the work as a version: commit everything in the project on this session's own branch (never main or dev; never pushes). Gives {{hash, branch}}.",
            Schema(new JsonObject { ["message"] = Prop("string", $"one line, at most {BuildTools.MaxMessage} characters") }, "message")),
        Tool("screenshot", "Make the pictures of the app you are building (375 and 1440 px, light and dark, made-up data) with the base's picture mode and show them on the page. Builds the app and starts a throwaway instance: it takes minutes; one run at a time. Gives the picture file names, or the error (cannot_run: no Chromium or Docker here).",
            Schema(new JsonObject
            {
                ["pages"] = new JsonObject
                {
                    ["type"] = "array", ["minItems"] = 1, ["maxItems"] = ShotTools.MaxPages,
                    ["items"] = Schema(new JsonObject { ["name"] = Prop("string", $"kebab-case, up to {ShotTools.MaxName} characters"), ["path"] = Prop("string", $"the page, starts with /, up to {ShotTools.MaxPath} characters") }, "name", "path"),
                },
            }, "pages")),
        Tool("install_request", "Ask the owner to install an app of the store once it is finished and in the store. Only records the request; nothing is installed until he confirms on the page. Does not wait: never say the app is installed.",
            Schema(new JsonObject { ["app"] = Prop("string", "the store app id: a-z, 0-9 and -, at most 40") }, "app")),
        Tool("update_request", "Ask the owner to update an installed app of the store to its current version. Only records the request; nothing happens until he confirms on the page. Does not wait.",
            Schema(new JsonObject { ["app"] = Prop("string", "the store app id: a-z, 0-9 and -, at most 40") }, "app")),
        Tool("kit_lookup", "Look up a part of the base kit (a component such as Chips): its lines in the guide contents and its summary comment. Read-only.",
            Schema(new JsonObject { ["part"] = Prop("string", "the part's name, letters only") }, "part")),
        Tool("rule_lookup", "Look up one rule of the base by its number: its line in the index and its paragraph. Read-only.",
            Schema(new JsonObject { ["id"] = Prop("string", "the rule number, such as AUTH-03") }, "id")),
        Tool("ask", "Ask the owner and wait for the answer. Gives choices with your recommendation; the answer comes back as {answers:[{id,answer}]}. If no answer arrives in time, timedOut is true: go on with your recommendation and say so.",
            Schema(new JsonObject
            {
                ["questions"] = new JsonObject
                {
                    ["type"] = "array", ["maxItems"] = Validation.MaxQuestions,
                    ["items"] = Schema(new JsonObject
                    {
                        ["id"] = Prop("string", "short id"),
                        ["text"] = Prop("string", $"the question, at most {Validation.MaxQuestionText} characters"),
                        ["choices"] = new JsonObject { ["type"] = "array", ["maxItems"] = Validation.MaxChoices, ["items"] = new JsonObject { ["type"] = "string" } },
                        ["recommended"] = Prop("string", "one of the choices"),
                    }, "id", "text"),
                },
                ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("plain", "technical"), ["description"] = "how technical the questions are" },
            }, "questions")));

    static JsonObject Tool(string name, string description, JsonObject schema) =>
        new() { ["name"] = name, ["description"] = description, ["inputSchema"] = schema };
}
