using Base.Accounts;
using Base.Core;
using Base.Data;
using Base.Service;
using Base.Web.Settings;
using Dev.DockerApp;
using Dev.Integrations.DockerApp;
using Dev.Integrations.Runner;
using Dev.Runner;
using Dev.Work;
using Microsoft.Extensions.DependencyInjection;

namespace Dev.Tests;

/// <summary>
/// The owner's answer to an agent's install or update request, with the runner and the docker app in memory (stand-ins) and the real app on the test database: on confirm the store's step runs first and the request is
/// marked confirmed only when it gave a job; a refused step leaves the request open; a decline never asks the store; a request that is not open is refused and starts nothing.
/// </summary>
public class SettleInstallRequestTests
{
    private static readonly Guid Session = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private const string DockerOrigin = "http://127.0.0.1:9";

    private sealed class FakeRunner : IRunnerClient
    {
        public List<RunnerInstallRequest> Requests { get; } = [];
        public List<string> Log { get; } = [];
        public Task<RunnerReply<RunnerWork>> WorkAsync(RunnerAccess access, Guid id, long? after, int waitSeconds, CancellationToken ct) =>
            Task.FromResult(RunnerReply<RunnerWork>.Of(new RunnerWork([], "", null, [], Requests: [.. Requests])));
        public Task<RunnerReply<bool>> SettleRequestAsync(RunnerAccess access, Guid id, string requestId, bool confirm, CancellationToken ct)
        {
            Log.Add((confirm ? "confirmed " : "declined ") + requestId);
            var i = Requests.FindIndex(r => r.Id == requestId && r.State == "open");
            if (i < 0) return Task.FromResult(RunnerReply<bool>.Fail(RunnerCodes.Refused, "unknown_request"));
            Requests[i] = Requests[i] with { State = confirm ? "confirmed" : "declined" };
            return Task.FromResult(RunnerReply<bool>.Of(true));
        }
        static T No<T>() => throw new NotSupportedException();
        public Task<RunnerReply<string>> HealthAsync(RunnerAccess a, CancellationToken ct) => No<Task<RunnerReply<string>>>();
        public Task<RunnerReply<IReadOnlyList<string>>> AccountsAsync(RunnerAccess a, CancellationToken ct) => No<Task<RunnerReply<IReadOnlyList<string>>>>();
        public Task<RunnerReply<IReadOnlyList<string>>> ProjectsAsync(RunnerAccess a, CancellationToken ct) => No<Task<RunnerReply<IReadOnlyList<string>>>>();
        public Task<RunnerReply<IReadOnlyList<RunnerSession>>> SessionsAsync(RunnerAccess a, CancellationToken ct) => No<Task<RunnerReply<IReadOnlyList<RunnerSession>>>>();
        public Task<RunnerReply<RunnerSession>> StartAsync(RunnerAccess a, StartSessionInput i, CancellationToken ct) => No<Task<RunnerReply<RunnerSession>>>();
        public Task<RunnerReply<RunnerSession>> StopAsync(RunnerAccess a, Guid id, CancellationToken ct) => No<Task<RunnerReply<RunnerSession>>>();
        public Task<RunnerReply<IReadOnlyList<RunnerEvent>>> EventsAsync(RunnerAccess a, Guid id, int after, CancellationToken ct) => No<Task<RunnerReply<IReadOnlyList<RunnerEvent>>>>();
        public Task<RunnerReply<bool>> AnswerAsync(RunnerAccess a, Guid id, string q, string? c, string? t, CancellationToken ct) => No<Task<RunnerReply<bool>>>();
        public Task<RunnerReply<byte[]>> ShotAsync(RunnerAccess a, Guid id, string r, string f, CancellationToken ct) => No<Task<RunnerReply<byte[]>>>();
        public Task<RunnerReply<IReadOnlyList<RunnerTool>>> ToolsAsync(RunnerAccess a, CancellationToken ct) => No<Task<RunnerReply<IReadOnlyList<RunnerTool>>>>();
        public Task<RunnerReply<RunnerTool>> UpdateToolAsync(RunnerAccess a, string n, CancellationToken ct) => No<Task<RunnerReply<RunnerTool>>>();
        public Task<RunnerReply<RunnerTool>> RollbackToolAsync(RunnerAccess a, string n, CancellationToken ct) => No<Task<RunnerReply<RunnerTool>>>();
        public Task<RunnerReply<RunnerTool>> SetToolAutoAsync(RunnerAccess a, string n, bool on, CancellationToken ct) => No<Task<RunnerReply<RunnerTool>>>();
    }

    private sealed class FakeDocker : IDockerAppClient
    {
        public List<string> Started { get; } = [];
        public DockerAppReply<string> Answer { get; set; } = DockerAppReply<string>.Of("job-1");
        public Task<DockerAppReply<string>> StartInstallAsync(DockerAppAccess access, string app, string? host, bool replace, CancellationToken ct)
        {
            Started.Add((replace ? "update " : "install ") + app);
            return Task.FromResult(Answer);
        }
        public Task<DockerAppReply<IReadOnlyList<StoreApp>>> AppsAsync(DockerAppAccess a, CancellationToken ct) => throw new NotSupportedException();
        public Task<DockerAppReply<string>> StartUninstallAsync(DockerAppAccess a, string app, CancellationToken ct) => throw new NotSupportedException();
        public Task<DockerAppReply<InstallJob>> JobAsync(DockerAppAccess a, string id, CancellationToken ct) => throw new NotSupportedException();
    }

    private static async Task<(AppKit Kit, FakeRunner Runner, FakeDocker Docker, Guid Admin)> Start(params RunnerInstallRequest[] requests)
    {
        var runner = new FakeRunner();
        runner.Requests.AddRange(requests);
        var docker = new FakeDocker();
        var kit = await AppKit.StartAsync(replace: s =>
        {
            s.AddSingleton<IRunnerClient>(runner);
            s.AddSingleton<IDockerAppClient>(docker);
        });
        var sp = kit.App.Services;
        await sp.GetRequiredService<RunnerLink>().SaveUrlAsync("http://127.0.0.1:8", default);
        await sp.GetRequiredService<RunnerLink>().SaveKeyAsync("made-up-runner-key", default);
        await sp.GetRequiredService<SettingsStore>().SetInstanceAsync(DockerAppSettingRules.Url, "\"" + DockerOrigin + "\"", default);
        await using (var tx = await SqlTx.BeginAsync(sp.GetRequiredService<DataSources>().Write, default))
        {
            await sp.GetRequiredService<AppConnectionStore>().SaveAsync(tx, DockerOrigin, ConnectionKind.App, "Docker app", DockerOrigin, "made-up-docker-key", ["install"], null, null, null, null, null, null, null, default);
            await tx.CommitAsync(default);
        }
        var admin = await kit.AddPersonAsync("Test Admin", "admin");
        return (kit, runner, docker, admin.Id);
    }

    private static Task<Result<SettledRequest>> Settle(AppKit kit, Guid person, string requestId, bool confirm, string role = "admin")
    {
        var scope = kit.App.Services.CreateAsyncScope().ServiceProvider.GetRequiredService<RequestScope>();
        scope.UseCaller(new Caller(person, role, "Test Admin", Caller.DefaultLanguage, Caller.DefaultTheme, null, Guid.NewGuid(), "form-token", false));
        return scope.Run(kit.App.Services.GetRequiredService<SettleInstallRequest>(), new SettleRequestInput(Session, requestId, confirm), default).AsTask();
    }

    private static RunnerInstallRequest Open(string id, string kind, string app) => new(id, kind, app, null, "open");

    [Fact]
    public async Task Confirm_runs_the_store_step_first_and_then_marks_the_request_confirmed()
    {
        var (kit, runner, docker, admin) = await Start(Open("r1", "install", "my-app"), Open("r2", "update", "other-app"));
        await using var _ = kit;
        var install = await Settle(kit, admin, "r1", true);
        Assert.True(install.Ok);
        Assert.Equal("job-1", install.Value!.JobId);
        var update = await Settle(kit, admin, "r2", true);
        Assert.Equal("job-1", update.Value!.JobId);
        Assert.Equal(["install my-app", "update other-app"], docker.Started);
        Assert.Equal(["confirmed r1", "confirmed r2"], runner.Log);
        Assert.All(runner.Requests, r => Assert.Equal("confirmed", r.State));
    }

    [Fact]
    public async Task A_refused_store_step_leaves_the_request_open()
    {
        var (kit, runner, docker, admin) = await Start(Open("r1", "install", "my-app"));
        await using var _ = kit;
        docker.Answer = DockerAppReply<string>.Fail(DockerAppCodes.Exists);
        var result = await Settle(kit, admin, "r1", true);
        Assert.False(result.Ok);
        Assert.Equal(DockerAppCodes.Exists, result.Error!.Code);
        Assert.Equal(["install my-app"], docker.Started);
        Assert.Empty(runner.Log);
        Assert.Equal("open", runner.Requests.Single().State);
    }

    [Fact]
    public async Task Decline_never_asks_the_store()
    {
        var (kit, runner, docker, admin) = await Start(Open("r1", "install", "my-app"));
        await using var _ = kit;
        var result = await Settle(kit, admin, "r1", false);
        Assert.True(result.Ok);
        Assert.Null(result.Value!.JobId);
        Assert.Empty(docker.Started);
        Assert.Equal("declined", runner.Requests.Single().State);
    }

    [Fact]
    public async Task A_request_that_is_not_open_or_unknown_starts_nothing()
    {
        var (kit, runner, docker, admin) = await Start(Open("r1", "install", "my-app"), new RunnerInstallRequest("r2", "install", "done-app", null, "confirmed"));
        await using var _ = kit;
        Assert.Equal("runner_request_gone", (await Settle(kit, admin, "r2", true)).Error!.Code);
        Assert.Equal("runner_request_gone", (await Settle(kit, admin, "nope", true)).Error!.Code);
        Assert.Equal("runner_request_gone", (await Settle(kit, admin, "r2", false)).Error!.Code);
        Assert.False((await Settle(kit, admin, "Bad Id!", true)).Ok);
        Assert.Empty(docker.Started);
        Assert.Equal("open", runner.Requests[0].State);
    }

    [Fact]
    public async Task A_person_without_the_store_permission_starts_nothing()
    {
        var (kit, runner, docker, _) = await Start(Open("r1", "install", "my-app"));
        await using var _ = kit;
        var result = await Settle(kit, Guid.NewGuid(), "r1", true, role: "reader");
        Assert.False(result.Ok);
        Assert.Empty(docker.Started);
        Assert.Empty(runner.Log);
    }
}
