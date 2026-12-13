using System.Globalization;
using System.Text.Json.Nodes;

namespace Dev.Integrations.Runner;

/// <summary>The tool calls of the runner client (the same rules as every other call: <see cref="SendAsync"/>).</summary>
public sealed partial class RunnerClient
{
    public async Task<RunnerReply<IReadOnlyList<RunnerTool>>> ToolsAsync(RunnerAccess access, CancellationToken ct)
    {
        var (fail, node) = await SendAsync(access, HttpMethod.Get, "/v1/tools", null, ct);
        if (fail is not null) return fail.To<IReadOnlyList<RunnerTool>>();
        if (node?["tools"] is not JsonArray array) return RunnerReply<IReadOnlyList<RunnerTool>>.Fail(RunnerCodes.BadAnswer);
        return RunnerReply<IReadOnlyList<RunnerTool>>.Of([.. array.Select(Tool).OfType<RunnerTool>()]);
    }

    /// <summary>Starts an update; the runner answers at once (the download goes on), the page reads the list again to see the end.</summary>
    public Task<RunnerReply<RunnerTool>> UpdateToolAsync(RunnerAccess access, string name, CancellationToken ct) => ToolCallAsync(access, name, "update", "{}", ct);

    public Task<RunnerReply<RunnerTool>> RollbackToolAsync(RunnerAccess access, string name, CancellationToken ct) => ToolCallAsync(access, name, "rollback", "{}", ct);

    public Task<RunnerReply<RunnerTool>> SetToolAutoAsync(RunnerAccess access, string name, bool on, CancellationToken ct) =>
        ToolCallAsync(access, name, "auto", new JsonObject { ["on"] = on }.ToJsonString(), ct);

    private async Task<RunnerReply<RunnerTool>> ToolCallAsync(RunnerAccess access, string name, string action, string body, CancellationToken ct)
    {
        if (!ToolNameOk(name)) return RunnerReply<RunnerTool>.Fail(RunnerCodes.Refused, "not_found");   // never put anything else into a path
        var (fail, node) = await SendAsync(access, HttpMethod.Post, $"/v1/tools/{name}/{action}", body, ct);
        if (fail is not null) return fail.To<RunnerTool>();
        return Tool(node) is { } t ? RunnerReply<RunnerTool>.Of(t) : RunnerReply<RunnerTool>.Fail(RunnerCodes.BadAnswer);
    }

    /// <summary>A tool name as the runner has them: kebab-case, short.</summary>
    internal static bool ToolNameOk(string? name) => name is { Length: > 0 and <= 32 } && name.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-') && name[0] != '-' && name[^1] != '-' && !name.Contains("--");

    private static RunnerTool? Tool(JsonNode? n) =>
        n is not null && Text(n["name"]) is { } name && ToolNameOk(name)
            ? new RunnerTool(name, Text(n["version"]), Text(n["previous"]), Text(n["newest"]), Date(n["lastCheck"]), Text(n["lastError"]),
                n["automatic"] is JsonValue a && a.TryGetValue<bool>(out var auto) && auto, n["updating"] is JsonValue u && u.TryGetValue<bool>(out var up) && up)
            : null;
}
