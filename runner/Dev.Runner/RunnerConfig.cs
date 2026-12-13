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
    int MaxSessions = 8,
    TimeSpan? AskTimeout = null,
    string? SkillsDir = null,
    BuildSettings? Build = null)
{
    /// <summary>The settings of check_run and version_save (RUNNER_CHECK_CMD, RUNNER_CHECK_TIMEOUT_MINUTES, RUNNER_GIT_AUTHOR).</summary>
    public BuildSettings BuildTools => Build ?? new BuildSettings();

    /// <summary>How long the tool ask waits for the owner (RUNNER_ASK_TIMEOUT_MINUTES, default 30).</summary>
    public TimeSpan AskWait => AskTimeout ?? TimeSpan.FromMinutes(30);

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
            get("RUNNER_TMUX_SOCKET") is { Length: > 0 } s ? s : null,
            AskTimeout: get("RUNNER_ASK_TIMEOUT_MINUTES") is { Length: > 0 } m
                ? int.TryParse(m, out var min) && min is >= 1 and <= 720 ? TimeSpan.FromMinutes(min) : throw new InvalidOperationException("RUNNER_ASK_TIMEOUT_MINUTES must be 1 to 720")
                : null,
            SkillsDir: get("RUNNER_SKILLS") is { Length: > 0 } k ? Path.GetFullPath(k) : null,
            Build: BuildSettings.FromEnvironment(get));
    }
}
