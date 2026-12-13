using Base.Core;
using Base.Service;
using Dev.Integrations.Runner;
using Dev.Runner;
using Dev.Sessions;
using Dev.Store;

namespace Dev.Work;

/// <summary>
/// The owner's answer to an install or update request the agent made (tools install_request and update_request). Confirm: the request is read from the runner (its kind and app are never taken from the caller), the store service
/// same step as <see cref="InstallApp"/> or <see cref="UpdateApp"/> (the <see cref="StoreInstaller"/>) starts, and only when that gave a job is the request marked confirmed. The permission is the store's, as for those services (one service names one permission; docs/DECISIONS.md 26 says why `dev.runner` is not required too).
/// Decline: the request is only marked declined; the store is not asked. The page's button is the confirmation of the owner (nothing installs by the agent's word alone).
/// </summary>
[NoTool("an install changes the server; only the owner's button settles a request (TOOL-04)")]
public sealed class SettleInstallRequest(RunnerLink link, IRunnerClient runner, StoreInstaller installer) : Service<SettleRequestInput, SettledRequest>
{
    public override ServiceInfo Info => new(Op.Execute, StorePermissions.Store) { Danger = Danger.Dangerous };

    protected override Error? Validate(SettleRequestInput input) => input.Check().Error;

    protected override async ValueTask<Result<SettledRequest>> Run(Call<SettleRequestInput> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var (clean, _) = c.In.Check();
        string? job = null;
        if (clean.Confirm)
        {
            var work = await runner.WorkAsync(access.Value, clean.Session, c.Ct);
            if (!work.Ok) return RunnerErrors.From(work);
            var request = work.Value!.Requests?.FirstOrDefault(r => r.Id == clean.RequestId && r.State == "open");
            if (request is null) return Error.NotFound("runner_request_gone", "The request is not open any more.");
            var started = await installer.StartAsync(new StoreAppRef(request.App), replace: request.Kind == "update", c.Ct);
            if (!started.Ok) return started.Error!;
            job = started.Value!.Id;
        }
        var settled = await runner.SettleRequestAsync(access.Value, clean.Session, clean.RequestId!, clean.Confirm, c.Ct);
        return settled.Ok ? new SettledRequest(job) : RunnerErrors.From(settled);
    }
}
