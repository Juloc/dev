namespace Dev.Runner;

/// <summary>The settings of the runner. They come from the environment only; the key itself is never stored, only its SHA-256.</summary>
public sealed record RunnerConfig(
    string KeySha256,
    string ProjectsRoot,
    string StateDir,
    string AccountsRoot,
    string Listen,
    string EngineClaude,
    string? TmuxSocket = null,
    int MaxSessions = 8)
{
    public static RunnerConfig FromEnvironment(Func<string, string?> get)
    {
        string Need(string name) =>
            get(name) is { Length: > 0 } v ? v : throw new InvalidOperationException($"{name} is not set");
        var key = Need("RUNNER_KEY_SHA256").Trim().ToLowerInvariant();
        if (key.Length != 64 || !key.All(Uri.IsHexDigit))
            throw new InvalidOperationException("RUNNER_KEY_SHA256 must be 64 hex digits");
        return new RunnerConfig(
            key,
            Path.GetFullPath(Need("RUNNER_PROJECTS")),
            Path.GetFullPath(Need("RUNNER_STATE")),
            Path.GetFullPath(Need("RUNNER_ACCOUNTS")),
            get("RUNNER_LISTEN") is { Length: > 0 } l ? l : "127.0.0.1:8780",
            get("RUNNER_ENGINE_CLAUDE") is { Length: > 0 } e ? e : "claude",
            get("RUNNER_TMUX_SOCKET") is { Length: > 0 } s ? s : null);
    }
}
