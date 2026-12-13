using Base.Core;
using Dev.DockerApp;
using Dev.Integrations.DockerApp;

namespace Dev.Store;

/// <summary>
/// Starts the install (or, with <c>replace</c>, the update) of one app of the store's catalog and returns the job to follow. The one place for this step (SVC-01): the services <see cref="InstallApp"/> and <see cref="UpdateApp"/> (the owner's button)
/// and <c>SettleInstallRequest</c> (the owner's confirmation of an agent's request) all go through it, because a service cannot call another service (services are singletons, the request's scope is not). The caller holds the permission <see cref="StorePermissions.Store"/>.
/// </summary>
public sealed class StoreInstaller(DockerAppLink link, IDockerAppClient client)
{
    public async ValueTask<Result<JobStarted>> StartAsync(StoreAppRef input, bool replace, CancellationToken ct)
    {
        var (clean, error) = input.Check();
        if (error is not null) return error;
        var access = await link.OpenAsync(ct);
        if (!access.Ok) return access.Error!;
        var reply = await client.StartInstallAsync(access.Value, clean.App!, clean.Host, replace, ct);
        return reply.Ok ? new JobStarted(reply.Value!) : DockerAppErrors.From(reply);
    }
}
