namespace Dev.Integrations.Runner;

/// <summary>Where the runner is and the key for it. The key is only ever put into the Authorization header.</summary>
public sealed record RunnerAccess(string BaseUrl, string Key)
{
    // never print the key, not even by accident (a log of a record, an exception message)
    public override string ToString() => "RunnerAccess(" + BaseUrl + ")";
}

public sealed record RunnerSession(Guid Id, string Project, string Account, string Name, string State, DateTimeOffset? Started, DateTimeOffset? LastEvent, string LastText);

public sealed record RunnerEvent(int N, DateTimeOffset? Time, string Event, string? Tool, string Text);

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
