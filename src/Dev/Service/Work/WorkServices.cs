using Base.Core;
using Base.Service;
using Dev.Integrations.Runner;
using Dev.Runner;
using Dev.Sessions;

namespace Dev.Work;

/// <summary>What the agent of one session reports: the plan, the live line and the open questions (the tools of the runner's MCP server, docs/RUNNER.md). Same permission as the sessions; the data is in the runner, so no connection is opened.</summary>
[NoTool("the work of the agent is for the owner's page; a tool never reads it (TOOL-04)")]
public sealed class GetWork(RunnerLink link, IRunnerClient runner) : Service<Guid, RunnerWork>
{
    public override ServiceInfo Info => new(Op.Execute, DevPermissions.Runner);

    protected override async ValueTask<Result<RunnerWork>> Run(Call<Guid> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var reply = await runner.WorkAsync(access.Value, c.In, ct: c.Ct);
        return reply.Ok ? reply.Value! : RunnerErrors.From(reply);
    }
}

/// <summary>Answers one open question of a session. It needs the same permission as starting a session (the answer steers the agent); the button of the answer form is the confirmation.</summary>
[NoTool("an answer steers the agent and is the owner's own step (TOOL-04)")]
public sealed class AnswerQuestion(RunnerLink link, IRunnerClient runner) : Service<AnswerInput, None>
{
    public override ServiceInfo Info => new(Op.Execute, DevPermissions.Runner);

    protected override Error? Validate(AnswerInput input) => input.Check().Error;

    protected override async ValueTask<Result<None>> Run(Call<AnswerInput> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var (clean, _) = c.In.Check();
        var reply = await runner.AnswerAsync(access.Value, clean.Session, clean.QuestionId!, clean.Choice, clean.Text, c.Ct);
        return reply.Ok ? new None() : RunnerErrors.From(reply);
    }
}

/// <summary>The input of <see cref="GetShot"/>: the session, the run id from the work view and the png file name.</summary>
public sealed record ShotInput(Guid Session, string RunId, string File);

/// <summary>One picture of the tool screenshot, as png bytes (at most 5 MiB). Same permission as the work view; the run id and the file name are checked again by the client.</summary>
[NoTool("a picture is for the owner's page; a tool never reads it (TOOL-04)")]
public sealed class GetShot(RunnerLink link, IRunnerClient runner) : Service<ShotInput, byte[]>
{
    public override ServiceInfo Info => new(Op.Read, DevPermissions.Runner);

    protected override async ValueTask<Result<byte[]>> Run(Call<ShotInput> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var reply = await runner.ShotAsync(access.Value, c.In.Session, c.In.RunId, c.In.File, c.Ct);
        return reply.Ok ? reply.Value! : RunnerErrors.From(reply);
    }
}
