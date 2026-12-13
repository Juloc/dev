namespace Dev.Integrations.Runner;

/// <summary>One coding tool of the runner (docs/RUNNER.md, "Tools"): the installed version, the previous one kept for the way back, the newest seen, the last check, the last error and the switch "automatic". <see cref="Updating"/> is true while an update runs.</summary>
public sealed record RunnerTool(string Name, string? Version, string? Previous, string? Newest, DateTimeOffset? LastCheck, string? LastError, bool Automatic, bool Updating);
