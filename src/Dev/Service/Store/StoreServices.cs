using Base.Core;
using Base.Service;
using Dev.DockerApp;
using Dev.Integrations.DockerApp;

namespace Dev.Store;

/// <summary>The one permission of everything about the store (the docker app's install door, SEC-03): only the administrator holds it (the role admin holds every permission).</summary>
public static class StorePermissions
{
    public const string Store = "dev.store";
}

/// <summary>Turns what the docker app client answered into the stable errors of the app (CODE-04). The texts are <c>err.&lt;code&gt;</c>; the door's own message is never passed on, only its short code in the English message.</summary>
public static class DockerAppErrors
{
    public static Error From<T>(DockerAppReply<T> reply) => reply.Code switch
    {
        DockerAppCodes.NotConnected => DockerAppLink.NotConnected(),
        DockerAppCodes.Offline => new Error(ErrorKind.Unavailable, DockerAppCodes.Offline, "The docker app does not answer."),
        DockerAppCodes.Denied => new Error(ErrorKind.BadGateway, DockerAppCodes.Denied, "The docker app does not accept the key."),
        DockerAppCodes.NotFound => Error.NotFound(DockerAppCodes.NotFound, "The store has no such app or job."),
        DockerAppCodes.Exists => Error.Conflict(DockerAppCodes.Exists, "The app is already installed."),
        DockerAppCodes.NotInstalled => Error.Conflict(DockerAppCodes.NotInstalled, "The app is not installed from the store."),
        DockerAppCodes.Protected => Error.Conflict(DockerAppCodes.Protected, "The app is protected."),
        DockerAppCodes.SystemApp => Error.Conflict(DockerAppCodes.SystemApp, "A system app cannot be changed from here."),
        DockerAppCodes.Refused => new Error(ErrorKind.Conflict, DockerAppCodes.Refused, "The docker app refused the request" + (reply.Detail is { } d ? " (" + d + ")." : ".")),
        DockerAppCodes.TooLarge => new Error(ErrorKind.BadGateway, DockerAppCodes.TooLarge, "The docker app's answer is too large."),
        DockerAppCodes.BadInput => Error.Invalid(DockerAppCodes.BadInput, "The app or job name is not valid."),
        _ => new Error(ErrorKind.BadGateway, DockerAppCodes.BadAnswer, "The docker app gave an answer that cannot be read."),
    };
}

/// <summary>The app a call is about, and for an install the optional address (host name) it should get. The docker app checks both again.</summary>
public sealed record StoreAppRef(string? App, string? Host = null)
{
    public (StoreAppRef Clean, Error? Error) Check()
    {
        var v = new Validator();
        var app = (App ?? "").Trim();
        if (app.Length == 0) v.Fail("app", Validator.Required); else if (!DockerAppClient.AppIdOk(app)) v.Fail("app", Validator.NotValid);
        var host = string.IsNullOrWhiteSpace(Host) ? null : Host.Trim();
        if (host is not null && !DockerAppClient.HostOk(host)) v.Fail("host", Validator.NotValid);
        return (new StoreAppRef(app, host), v.Error);
    }
}

public sealed record JobRef(string? Id)
{
    public (JobRef Clean, Error? Error) Check()
    {
        var v = new Validator();
        var id = (Id ?? "").Trim();
        if (id.Length == 0) v.Fail("id", Validator.Required); else if (!DockerAppClient.JobIdOk(id)) v.Fail("id", Validator.NotValid);
        return (new JobRef(id), v.Error);
    }
}

public sealed record StoreAppList(IReadOnlyList<StoreApp> Apps);

public sealed record JobStarted(string Id);

/// <summary>The apps of the store's catalog with the version an install would take and whether each is installed or blocked.</summary>
[NoTool("an install changes the server; only the owner's button starts it, and the store is not for a tool (TOOL-04)")]
public sealed class ListStoreApps(DockerAppLink link, IDockerAppClient client) : Service<None, StoreAppList>
{
    public override ServiceInfo Info => new(Op.Read, StorePermissions.Store);

    protected override async ValueTask<Result<StoreAppList>> Run(Call<None> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var reply = await client.AppsAsync(access.Value, c.Ct);
        return reply.Ok ? new StoreAppList(reply.Value!) : DockerAppErrors.From(reply);
    }
}

/// <summary>Starts the install of one app of the store's catalog (never anything else) and returns the job to follow. The button is the confirmation.</summary>
[NoTool("an install changes the server; only the owner's button starts it (TOOL-04)")]
public sealed class InstallApp(DockerAppLink link, IDockerAppClient client) : Service<StoreAppRef, JobStarted>
{
    public override ServiceInfo Info => new(Op.Execute, StorePermissions.Store) { Danger = Danger.Dangerous };

    protected override Error? Validate(StoreAppRef input) => input.Check().Error;

    protected override async ValueTask<Result<JobStarted>> Run(Call<StoreAppRef> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var (clean, _) = c.In.Check();
        var reply = await client.StartInstallAsync(access.Value, clean.App!, clean.Host, replace: false, c.Ct);
        return reply.Ok ? new JobStarted(reply.Value!) : DockerAppErrors.From(reply);
    }
}

/// <summary>Reinstalls an installed app from the catalog's current entry (<c>replace</c>): the data stays, the new version rolls out.</summary>
[NoTool("an update changes the server; only the owner's button starts it (TOOL-04)")]
public sealed class UpdateApp(DockerAppLink link, IDockerAppClient client) : Service<StoreAppRef, JobStarted>
{
    public override ServiceInfo Info => new(Op.Execute, StorePermissions.Store) { Danger = Danger.Dangerous };

    protected override Error? Validate(StoreAppRef input) => input.Check().Error;

    protected override async ValueTask<Result<JobStarted>> Run(Call<StoreAppRef> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var (clean, _) = c.In.Check();
        var reply = await client.StartInstallAsync(access.Value, clean.App!, clean.Host, replace: true, c.Ct);
        return reply.Ok ? new JobStarted(reply.Value!) : DockerAppErrors.From(reply);
    }
}

/// <summary>Starts the uninstall of one app and returns the job to follow.</summary>
[NoTool("an uninstall changes the server; only the owner's button starts it (TOOL-04)")]
public sealed class UninstallApp(DockerAppLink link, IDockerAppClient client) : Service<StoreAppRef, JobStarted>
{
    public override ServiceInfo Info => new(Op.Execute, StorePermissions.Store) { Danger = Danger.Dangerous };

    protected override Error? Validate(StoreAppRef input) => input.Check().Error;

    protected override async ValueTask<Result<JobStarted>> Run(Call<StoreAppRef> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var reply = await client.StartUninstallAsync(access.Value, c.In.Check().Clean.App!, c.Ct);
        return reply.Ok ? new JobStarted(reply.Value!) : DockerAppErrors.From(reply);
    }
}

/// <summary>The state of one job: steps, outcome, the address, and the question that waits for the owner (with the page to answer on, an address on the docker app only).</summary>
[NoTool("the job of an install is for the owner's page; a tool never reads it (TOOL-04)")]
public sealed class GetInstallJob(DockerAppLink link, IDockerAppClient client) : Service<JobRef, InstallJob>
{
    public override ServiceInfo Info => new(Op.Read, StorePermissions.Store);

    protected override Error? Validate(JobRef input) => input.Check().Error;

    protected override async ValueTask<Result<InstallJob>> Run(Call<JobRef> c)
    {
        var access = await link.OpenAsync(c.Ct);
        if (!access.Ok) return access.Error!;
        var reply = await client.JobAsync(access.Value, c.In.Check().Clean.Id!, c.Ct);
        return reply.Ok ? reply.Value! : DockerAppErrors.From(reply);
    }
}
