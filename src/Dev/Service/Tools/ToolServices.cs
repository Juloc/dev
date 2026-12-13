using Base.Core;
using Base.Service;
using Dev.Integrations.Runner;
using Dev.Runner;
using Dev.Sessions;

namespace Dev.Tools;

/// <summary>The tool a call is about; the runner checks the name against its own list again.</summary>
public sealed record ToolRef(string? Name)
{
    public (ToolRef Clean, Error? Error) Check()
    {
        var v = new Validator();
        var name = (Name ?? "").Trim();
        if (name.Length == 0) v.Fail("name", Validator.Required); else if (!RunnerClient.ToolNameOk(name)) v.Fail("name", Validator.NotValid);
        return (new ToolRef(name), v.Error);
    }
}

/// <summary>The switch "automatic" of one tool.</summary>
public sealed record ToolAuto(string? Name, bool On)
{
    public (ToolAuto Clean, Error? Error) Check()
    {
        var (clean, error) = new ToolRef(Name).Check();
        return (new ToolAuto(clean.Name, On), error);
    }
}

public sealed record ToolList(IReadOnlyList<RunnerTool> Tools);

/// <summary>What the runner says about a failed tool call, as the app's stable errors (CODE-04; texts <c>err.&lt;code&gt;</c>). The runner's own message is never passed on.</summary>
public static class ToolErrors
{
    public static Error From<T>(RunnerReply<T> reply) => reply.Detail switch
    {
        "not_found" when reply.Code == RunnerCodes.Refused => Error.NotFound("runner_tool_gone", "The runner has no such tool."),
        "update_running" => Error.Conflict("tool_busy", "The tool is being updated."),
        "no_previous" => Error.Conflict("tool_no_previous", "There is no previous version."),
        _ => RunnerErrors.From(reply),
    };
}

/// <summary>The coding tools of the runner with version, newest version, last check, last error and "automatic". Execute: the data is in the runner, no connection is opened.</summary>
[NoTool("the tools of the runner are the owner's machine; a tool never reads them (TOOL-04)")]
public sealed class ListTools(RunnerLink link, IRunnerClient runner) : Service<None, ToolList>
{
    public override ServiceInfo Info => new(Op.Execute, DevPermissions.Runner);

    protected override async ValueTask<Result<ToolList>> Run(Call<None> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var reply = await runner.ToolsAsync(access.Value, c.Ct);
        return reply.Ok ? new ToolList(reply.Value!) : ToolErrors.From(reply);
    }
}

/// <summary>Starts the update of one tool (the runner downloads, checks, self-tests and only then switches). Returns at once; the list shows when it is over. The button is the confirmation.</summary>
[NoTool("an update changes the machine's tools and is the owner's own step (TOOL-04)")]
public sealed class UpdateTool(RunnerLink link, IRunnerClient runner) : Service<ToolRef, RunnerTool>
{
    public override ServiceInfo Info => new(Op.Execute, DevPermissions.Runner) { Danger = Danger.Dangerous };

    protected override Error? Validate(ToolRef input) => input.Check().Error;

    protected override async ValueTask<Result<RunnerTool>> Run(Call<ToolRef> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var reply = await runner.UpdateToolAsync(access.Value, c.In.Check().Clean.Name!, c.Ct);
        return reply.Ok ? reply.Value! : ToolErrors.From(reply);
    }
}

/// <summary>Goes back to the previous version of one tool.</summary>
[NoTool("a rollback changes the machine's tools and is the owner's own step (TOOL-04)")]
public sealed class RollbackTool(RunnerLink link, IRunnerClient runner) : Service<ToolRef, RunnerTool>
{
    public override ServiceInfo Info => new(Op.Execute, DevPermissions.Runner) { Danger = Danger.Dangerous };

    protected override Error? Validate(ToolRef input) => input.Check().Error;

    protected override async ValueTask<Result<RunnerTool>> Run(Call<ToolRef> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var reply = await runner.RollbackToolAsync(access.Value, c.In.Check().Clean.Name!, c.Ct);
        return reply.Ok ? reply.Value! : ToolErrors.From(reply);
    }
}

/// <summary>Switches the nightly update of one tool on or off.</summary>
[NoTool("the switch changes what the machine installs by itself and is the owner's own step (TOOL-04)")]
public sealed class SetToolAuto(RunnerLink link, IRunnerClient runner) : Service<ToolAuto, RunnerTool>
{
    public override ServiceInfo Info => new(Op.Execute, DevPermissions.Runner);

    protected override Error? Validate(ToolAuto input) => input.Check().Error;

    protected override async ValueTask<Result<RunnerTool>> Run(Call<ToolAuto> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var (clean, _) = c.In.Check();
        var reply = await runner.SetToolAutoAsync(access.Value, clean.Name!, clean.On, c.Ct);
        return reply.Ok ? reply.Value! : ToolErrors.From(reply);
    }
}
