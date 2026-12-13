using Base.Accounts;
using Base.Core;
using Base.Service;
using Dev.Integrations.Runner;
using Dev.Runner;

namespace Dev.Sessions;

/// <summary>The one permission of everything about the runner and its sessions (SEC-03): only the administrator holds it (the role admin holds every permission).</summary>
public static class DevPermissions
{
    public const string Runner = "dev.runner";
}

/// <summary>Turns what the runner client answered into the stable errors of the app (CODE-04). The texts are <c>err.&lt;code&gt;</c>; the runner's own message is never passed on, only its short code in the English message.</summary>
public static class RunnerErrors
{
    public static Error From<T>(RunnerReply<T> reply) => reply.Code switch
    {
        RunnerCodes.NotSet => RunnerLink.NotSet(),
        RunnerCodes.Offline => new Error(ErrorKind.Unavailable, RunnerCodes.Offline, "The runner does not answer."),
        RunnerCodes.Denied => new Error(ErrorKind.BadGateway, RunnerCodes.Denied, "The runner does not accept the key."),
        RunnerCodes.Refused when reply.Detail == "unknown_question" => Error.NotFound("runner_question_gone", "The question is not open any more."),
        RunnerCodes.Refused when reply.Detail == "unknown_request" => Error.NotFound("runner_request_gone", "The request is not open any more."),
        RunnerCodes.Refused when reply.Detail == "not_found" => Error.NotFound("runner_session_gone", "The runner has no such session."),
        RunnerCodes.Refused => new Error(ErrorKind.Conflict, RunnerCodes.Refused, "The runner refused the request" + (reply.Detail is { } d ? " (" + d + ")." : ".")),
        RunnerCodes.TooLarge => new Error(ErrorKind.BadGateway, RunnerCodes.TooLarge, "The runner's answer is too large."),
        _ => new Error(ErrorKind.BadGateway, RunnerCodes.BadAnswer, "The runner gave an answer that cannot be read."),
    };
}

public sealed record SessionList(IReadOnlyList<RunnerSession> Sessions);

public sealed record RunnerChoices(IReadOnlyList<string> Projects, IReadOnlyList<string> Accounts);

public sealed record SessionView(RunnerSession Session, IReadOnlyList<RunnerEvent> Events);

/// <summary>The sessions of the runner, the newest first. Execute: the data is in the runner, so the framework opens no connection (the address and key are read by <see cref="RunnerLink"/> on its own: a page that asks for this declares a [Budget] and says why, PERF-02).</summary>
[NoTool("the runner holds the work of the agent; a tool never starts or reads it (TOOL-04)")]
public sealed class ListSessions(RunnerLink link, IRunnerClient runner) : Service<None, SessionList>
{
    public override ServiceInfo Info => new(Op.Execute, DevPermissions.Runner);

    protected override async ValueTask<Result<SessionList>> Run(Call<None> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var reply = await runner.SessionsAsync(access.Value, c.Ct);
        return reply.Ok ? new SessionList([.. reply.Value!.OrderByDescending(s => s.Started ?? DateTimeOffset.MinValue)]) : RunnerErrors.From(reply);
    }
}

/// <summary>The projects and accounts the runner offers, for the two selects of the form "New session".</summary>
[NoTool("the runner holds the work of the agent; a tool never starts or reads it (TOOL-04)")]
public sealed class ReadRunnerChoices(RunnerLink link, IRunnerClient runner) : Service<None, RunnerChoices>
{
    public override ServiceInfo Info => new(Op.Execute, DevPermissions.Runner);

    protected override async ValueTask<Result<RunnerChoices>> Run(Call<None> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var projects = await runner.ProjectsAsync(access.Value, c.Ct);
        if (!projects.Ok) return RunnerErrors.From(projects);
        var accounts = await runner.AccountsAsync(access.Value, c.Ct);
        if (!accounts.Ok) return RunnerErrors.From(accounts);
        return new RunnerChoices([.. projects.Value!.Where(NewSession.IsKebab)], [.. accounts.Value!.Where(NewSession.IsKebab)]);
    }
}

/// <summary>Starts a session of Claude Code in a project with an account. The input checks itself first (FORM-02). Dangerous (it makes an agent work on the machine); the owner's rule is that the button of the form is the confirmation.</summary>
[NoTool("starting an agent on the machine is the owner's own step (TOOL-04)")]
public sealed class StartSession(RunnerLink link, IRunnerClient runner) : Service<NewSession, RunnerSession>
{
    public override ServiceInfo Info => new(Op.Execute, DevPermissions.Runner) { Danger = Danger.Dangerous };

    protected override Error? Validate(NewSession input) => input.Check().Error;

    protected override async ValueTask<Result<RunnerSession>> Run(Call<NewSession> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var (clean, _) = c.In.Check();
        var reply = await runner.StartAsync(access.Value, new StartSessionInput(clean.Project!, clean.Account!, clean.Prompt ?? "", clean.Name ?? ""), c.Ct);
        return reply.Ok ? reply.Value! : RunnerErrors.From(reply);
    }
}

/// <summary>Stops a session (the runner kills its tmux session). The id is a guid, so nothing else can be sent in its place.</summary>
[NoTool("stopping an agent is the owner's own step (TOOL-04)")]
public sealed class StopSession(RunnerLink link, IRunnerClient runner) : Service<Guid, RunnerSession>
{
    public override ServiceInfo Info => new(Op.Execute, DevPermissions.Runner) { Danger = Danger.Dangerous };

    protected override async ValueTask<Result<RunnerSession>> Run(Call<Guid> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var reply = await runner.StopAsync(access.Value, c.In, c.Ct);
        return reply.Ok ? reply.Value! : RunnerErrors.From(reply);
    }
}

/// <summary>One session with its newest events (oldest of them first). The runner gives at most 200 events a call; to reach the newest ones of a long session the service asks on from the last number it got, at most <see cref="Rounds"/> times, and keeps the last <see cref="Keep"/>.</summary>
[NoTool("the events hold what the agent did; a tool never reads them (TOOL-04)")]
public sealed class ReadSessionEvents(RunnerLink link, IRunnerClient runner) : Service<Guid, SessionView>
{
    public const int Rounds = 5, Keep = 100;

    public override ServiceInfo Info => new(Op.Execute, DevPermissions.Runner);

    protected override async ValueTask<Result<SessionView>> Run(Call<Guid> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var sessions = await runner.SessionsAsync(access.Value, c.Ct);
        if (!sessions.Ok) return RunnerErrors.From(sessions);
        if (sessions.Value!.FirstOrDefault(s => s.Id == c.In) is not { } session) return Error.NotFound("runner_session_gone", "The runner has no such session.");
        var events = new List<RunnerEvent>();
        var after = 0;
        for (var round = 0; round < Rounds; round++)
        {
            var reply = await runner.EventsAsync(access.Value, c.In, after, c.Ct);
            if (!reply.Ok) return RunnerErrors.From(reply);
            var got = reply.Value!;
            events.AddRange(got);
            if (got.Count < 200) break;
            after = got[^1].N;
        }
        return new SessionView(session, events.Count <= Keep ? events : events.GetRange(events.Count - Keep, Keep));
    }
}

/// <summary>Whether the runner address and key are set (never the key). Execute: the settings are read on the store's own connection.</summary>
[NoTool("the settings of the link to the runner are the administrator's page (TOOL-04)")]
public sealed class ReadRunnerState(RunnerLink link) : Service<None, RunnerState>
{
    public override ServiceInfo Info => new(Op.Execute, DevPermissions.Runner, Area.Admin);

    protected override async ValueTask<Result<RunnerState>> Run(Call<None> c) => await link.StateAsync(c.Ct);
}

/// <summary>The key made once, with its SHA-256 in hex for the runner's <c>RUNNER_KEY_SHA256</c>. Shown once, never stored in the clear.</summary>
public sealed record RunnerKeyMade(string Key, string Sha256)
{
    public override string ToString() => "RunnerKeyMade(" + Sha256 + ")";
}

/// <summary>
/// Makes a new runner key: 32 random bytes, sealed into the settings, shown ONCE. The old key stops working at once (the runner takes the new SHA-256 only when its owner changes it, so the link is broken until then and the page says so). A dangerous step with a
/// step-up (AUTH-15): the button of its form is the confirmation. The history gets <c>runner.key</c> without the key.
/// </summary>
[NoTool("it makes the key to the runner; never a tool (TOOL-04)")]
public sealed class MakeRunnerKey(RunnerLink link, AuditStore audit) : Service<None, RunnerKeyMade>
{
    public const string Purpose = "runner.key";

    public override ServiceInfo Info => new(Op.Execute, DevPermissions.Runner, Area.Admin) { StepUp = Purpose, Secret = true };

    protected override async ValueTask<Result<RunnerKeyMade>> Run(Call<None> c)
    {
        var key = RunnerKeys.Make();
        await link.SaveKeyAsync(key, c.Ct);
        await audit.AddAsync(c.Caller.Name, "runner.key", c.Client.Address, "", c.Ct);
        return new RunnerKeyMade(key, RunnerKeys.Sha256Hex(key));
    }
}

/// <summary>What the form of the runner address sends: the address, or empty for no runner.</summary>
public sealed record RunnerUrlInput(string? Url);

/// <summary>
/// Sets the runner address. The address decides where the key is sent, so it is as dangerous as making the key: a step-up (AUTH-15), and the button of the form is the confirmation. Empty means no runner; anything else must pass
/// <see cref="RunnerSettingRules.NormalizeUrl"/>. A new origin removes the stored key (it was made for the old host). The history gets <c>runner.url</c> without the address.
/// </summary>
[NoTool("it decides where the runner key is sent; never a tool (TOOL-04)")]
public sealed class SetRunnerUrl(RunnerLink link, AuditStore audit) : Service<RunnerUrlInput, None>
{
    public const string Purpose = "runner.url";

    public override ServiceInfo Info => new(Op.Execute, DevPermissions.Runner, Area.Admin) { StepUp = Purpose };

    private static string? Clean(RunnerUrlInput input) => string.IsNullOrWhiteSpace(input.Url) ? "" : RunnerSettingRules.NormalizeUrl(input.Url);

    protected override Error? Validate(RunnerUrlInput input)
    {
        var v = new Validator();
        if (Clean(input) is null) v.Fail("url", Validator.NotValid);
        return v.Error;
    }

    protected override async ValueTask<Result<None>> Run(Call<RunnerUrlInput> c)
    {
        await link.ChangeUrlAsync(Clean(c.In) ?? "", c.Ct);     // a new origin removes the stored key: the page then shows "no key" and the person makes a new one
        await audit.AddAsync(c.Caller.Name, "runner.url", c.Client.Address, "", c.Ct);
        return new None();
    }
}
