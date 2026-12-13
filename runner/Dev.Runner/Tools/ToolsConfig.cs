namespace Dev.Runner.Tools;

/// <summary>
/// The settings of the tools updater (docs/RUNNER.md, "Tools"). The URLs are the vendors' own; a test points them at a local stub server (and then allows plain http on loopback only).
/// </summary>
public sealed record ToolsConfig(
    string ToolsDir,
    string StateDir,
    TimeSpan NightlyAt,
    IReadOnlyList<string> NightlyCommand,
    string DotnetChannel = "10.0",
    string NpmCommand = "npm",
    string NpmRegistry = "https://registry.npmjs.org",
    string NodeDist = "https://nodejs.org/dist",
    string DotnetMetadata = "https://builds.dotnet.microsoft.com/dotnet/release-metadata",
    string GithubApi = "https://api.github.com",
    bool AllowLoopbackHttp = false,
    TimeSpan? SelfTestTimeout = null,
    TimeSpan? NightlyJobTimeout = null)
{
    public TimeSpan SelfTestWait => SelfTestTimeout ?? TimeSpan.FromSeconds(30);
    public TimeSpan NightlyJobWait => NightlyJobTimeout ?? TimeSpan.FromHours(1);

    /// <summary>RUNNER_TOOLS_DIR (default /opt/tools), RUNNER_TOOLS_NIGHTLY ("HH:mm", default 03:30), RUNNER_TOOLS_NIGHTLY_COMMAND (words; default "devq nice -n 10" and this program), RUNNER_TOOLS_DOTNET_CHANNEL (default 10.0), RUNNER_TOOLS_NPM (default npm).</summary>
    public static ToolsConfig FromEnvironment(Func<string, string?> get, string stateDir, IReadOnlyList<string> selfCommand)
    {
        var at = TimeSpan.FromHours(3.5);
        if (get("RUNNER_TOOLS_NIGHTLY") is { Length: > 0 } t && !(TimeSpan.TryParseExact(t, "hh\\:mm", null, out at) && at < TimeSpan.FromDays(1)))
            throw new InvalidOperationException("RUNNER_TOOLS_NIGHTLY must be HH:mm");
        var channel = get("RUNNER_TOOLS_DOTNET_CHANNEL") is { Length: > 0 } c ? c : "10.0";
        if (!System.Text.RegularExpressions.Regex.IsMatch(channel, @"^[0-9]{1,2}\.[0-9]{1,2}$"))
            throw new InvalidOperationException("RUNNER_TOOLS_DOTNET_CHANNEL must look like 10.0");
        IReadOnlyList<string> command = get("RUNNER_TOOLS_NIGHTLY_COMMAND") is { Length: > 0 } words
            ? words.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            : [.. DefaultQueue(get("PATH")), .. selfCommand];
        return new ToolsConfig(
            Path.GetFullPath(get("RUNNER_TOOLS_DIR") is { Length: > 0 } d ? d : "/opt/tools"),
            stateDir, at, command, channel,
            get("RUNNER_TOOLS_NPM") is { Length: > 0 } n ? n : "npm");
    }

    /// <summary>"devq nice -n 10" where the job queue exists, else just "nice -n 10" (C-08).</summary>
    static string[] DefaultQueue(string? path) =>
        (path ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries).Any(p => File.Exists(Path.Combine(p, "devq")))
            ? ["devq", "nice", "-n", "10"] : ["nice", "-n", "10"];
}
