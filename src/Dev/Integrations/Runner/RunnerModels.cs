namespace Dev.Integrations.Runner;

/// <summary>Where the runner is and the key for it. The key is only ever put into the Authorization header.</summary>
public sealed record RunnerAccess(string BaseUrl, string Key)
{
    // never print the key, not even by accident (a log of a record, an exception message)
    public override string ToString() => "RunnerAccess(" + BaseUrl + ")";
}

public sealed record RunnerSession(Guid Id, string Project, string Account, string Name, string State, DateTimeOffset? Started, DateTimeOffset? LastEvent, string LastText);

public sealed record RunnerEvent(int N, DateTimeOffset? Time, string Event, string? Tool, string Text);

/// <summary>One step of the agent's plan; State is waiting, running, check, done or red.</summary>
public sealed record RunnerStep(string Id, string Title, string State, string Note);

/// <summary>A question of the agent that waits for the owner.</summary>
public sealed record RunnerQuestion(string Id, string Text, IReadOnlyList<string> Choices, string? Recommended, string Mode, DateTimeOffset? Asked);

/// <summary>One run of the check (tool check_run): green or red, how long, and only the failing lines; the full log stays in the runner.</summary>
public sealed record RunnerCheck(DateTimeOffset? Time, bool Green, int Seconds, bool Full, bool TimedOut, IReadOnlyList<string> Lines);

/// <summary>One saved version (tool version_save): the short hash of the commit on the session's branch.</summary>
public sealed record RunnerVersion(DateTimeOffset? Time, string Hash, string Message, string Branch);

/// <summary>One run of the tool screenshot: Files are the png names (fetch one with <c>IRunnerClient.ShotAsync</c>); Error is cannot_run, or the last lines of the output.</summary>
public sealed record RunnerShot(string Id, DateTimeOffset? Time, bool Ok, string? Error, IReadOnlyList<string> Files);

/// <summary>The agent's wish to install or update an app of the store (tools install_request and update_request). Kind is install or update; State is open, confirmed or declined. Nothing happens until the owner confirms.</summary>
public sealed record RunnerInstallRequest(string Id, string Kind, string App, DateTimeOffset? Asked, string State);

/// <summary>What the agent of one session reports through its tools: the plan, the live line (with its time), the open questions, the last checks (20) the saved versions (50) and the last 10 picture runs and the last 20 install requests. Rev is the runner's revision of the work (it rises on every change; 0 from an older runner). An older runner sends no checks, versions, shots and requests: they are then empty.</summary>
public sealed record RunnerWork(IReadOnlyList<RunnerStep> Plan, string Live, DateTimeOffset? LiveTime, IReadOnlyList<RunnerQuestion> Questions, IReadOnlyList<RunnerCheck>? Checks = null, IReadOnlyList<RunnerVersion>? Versions = null, IReadOnlyList<RunnerShot>? Shots = null, IReadOnlyList<RunnerInstallRequest>? Requests = null, long Rev = 0);

public sealed record StartSessionInput(string Project, string Account, string Prompt, string Name);

/// <summary>The stable codes of a failed call to the runner (CODE-04, texts <c>err.&lt;code&gt;</c>).</summary>
public static class RunnerCodes
{
    public const string NotSet = "runner_not_set", Offline = "runner_offline", Denied = "runner_denied", Refused = "runner_refused", BadAnswer = "runner_bad_answer", TooLarge = "runner_too_large";
}

/// <summary>An answer of the runner or why there is none. <see cref="Code"/> is one of <see cref="RunnerCodes"/>; <see cref="Detail"/> is the runner's own short error code (kebab or snake case only) when it sent one.</summary>
public sealed class RunnerReply<T>
{
    public T? Value { get; }
    public string? Code { get; }
    public string? Detail { get; }
    public bool Ok => Code is null;

    private RunnerReply(T? value, string? code, string? detail) { Value = value; Code = code; Detail = detail; }

    public static RunnerReply<T> Of(T value) => new(value, null, null);
    public static RunnerReply<T> Fail(string code, string? detail = null) => new(default, code, detail);
}
