using System.Net;
using Base.Core;
using Base.Service;
using Dev.Integrations.Runner;
using Dev.Runner;
using Dev.Sessions;
using Dev.Work;
using Microsoft.Extensions.DependencyInjection;

namespace Dev.Tests;

/// <summary>The pages of the sessions with the runner in memory: a refused start keeps what was typed, an unknown state is not live and has no Stop button, and a picture is asked for only with good names.</summary>
public class SessionPagesTests
{
    private static readonly Guid Session = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private sealed class FakeRunner : IRunnerClient
    {
        public string State { get; set; } = "running";
        public int ShotCalls { get; private set; }
        static T No<T>() => throw new NotSupportedException();
        public Task<RunnerReply<IReadOnlyList<string>>> AccountsAsync(RunnerAccess a, CancellationToken ct) => Task.FromResult(RunnerReply<IReadOnlyList<string>>.Of(["main"]));
        public Task<RunnerReply<IReadOnlyList<string>>> ProjectsAsync(RunnerAccess a, CancellationToken ct) => Task.FromResult(RunnerReply<IReadOnlyList<string>>.Of(["my-app"]));
        public Task<RunnerReply<RunnerSession>> StartAsync(RunnerAccess a, StartSessionInput i, CancellationToken ct) => Task.FromResult(RunnerReply<RunnerSession>.Fail(RunnerCodes.Refused, "busy"));
        public Task<RunnerReply<IReadOnlyList<RunnerSession>>> SessionsAsync(RunnerAccess a, CancellationToken ct) =>
            Task.FromResult(RunnerReply<IReadOnlyList<RunnerSession>>.Of([new RunnerSession(Session, "my-app", "main", "Made-up", State, null, null, "")]));
        public Task<RunnerReply<IReadOnlyList<RunnerEvent>>> EventsAsync(RunnerAccess a, Guid id, int after, CancellationToken ct) =>
            Task.FromResult(RunnerReply<IReadOnlyList<RunnerEvent>>.Of([.. Enumerable.Range(1, 30).Select(n => new RunnerEvent(n, null, "note", null, "event number " + n))]));
        public Task<RunnerReply<byte[]>> ShotAsync(RunnerAccess a, Guid id, string r, string f, CancellationToken ct) { ShotCalls++; return Task.FromResult(RunnerReply<byte[]>.Of([1])); }
        public Task<RunnerReply<string>> HealthAsync(RunnerAccess a, CancellationToken ct) => No<Task<RunnerReply<string>>>();
        public Task<RunnerReply<RunnerSession>> StopAsync(RunnerAccess a, Guid id, CancellationToken ct) => No<Task<RunnerReply<RunnerSession>>>();
        public Task<RunnerReply<RunnerWork>> WorkAsync(RunnerAccess a, Guid id, CancellationToken ct) => No<Task<RunnerReply<RunnerWork>>>();
        public Task<RunnerReply<bool>> AnswerAsync(RunnerAccess a, Guid id, string q, string? c, string? t, CancellationToken ct) => No<Task<RunnerReply<bool>>>();
        public Task<RunnerReply<bool>> SettleRequestAsync(RunnerAccess a, Guid id, string r, bool c, CancellationToken ct) => No<Task<RunnerReply<bool>>>();
        public Task<RunnerReply<IReadOnlyList<RunnerTool>>> ToolsAsync(RunnerAccess a, CancellationToken ct) => No<Task<RunnerReply<IReadOnlyList<RunnerTool>>>>();
        public Task<RunnerReply<RunnerTool>> UpdateToolAsync(RunnerAccess a, string n, CancellationToken ct) => No<Task<RunnerReply<RunnerTool>>>();
        public Task<RunnerReply<RunnerTool>> RollbackToolAsync(RunnerAccess a, string n, CancellationToken ct) => No<Task<RunnerReply<RunnerTool>>>();
        public Task<RunnerReply<RunnerTool>> SetToolAutoAsync(RunnerAccess a, string n, bool on, CancellationToken ct) => No<Task<RunnerReply<RunnerTool>>>();
    }

    private static async Task<(AppKit Kit, FakeRunner Runner, string Token, Guid Admin)> Start()
    {
        var runner = new FakeRunner();
        var kit = await AppKit.StartAsync(replace: s => s.AddSingleton<IRunnerClient>(runner));
        var sp = kit.App.Services;
        await sp.GetRequiredService<RunnerLink>().SaveUrlAsync("http://127.0.0.1:8", default);
        await sp.GetRequiredService<RunnerLink>().SaveKeyAsync("made-up-runner-key", default);
        var admin = await kit.AddPersonAsync("Test Admin", "admin");
        return (kit, runner, admin.Token, admin.Id);
    }

    [Fact]
    public async Task A_refused_start_without_fields_shows_the_form_again_with_the_typed_prompt()
    {
        var (kit, _, token, _) = await Start();
        await using var _ = kit;
        var post = kit.Get("/chats/new", token);
        post.Method = HttpMethod.Post;
        post.Headers.Add("X-Base", "1");
        post.Headers.Add("Origin", kit.Client.BaseAddress!.GetLeftPart(UriPartial.Authority));
        post.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["project"] = "my-app", ["account"] = "main", ["prompt"] = "keep this made-up prompt", ["name"] = "" });
        var response = await kit.Client.SendAsync(post);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("keep this made-up prompt", html);
    }

    [Theory]
    [InlineData("running", true)]
    [InlineData("waiting", true)]
    [InlineData("starting", true)]
    [InlineData("stopped", false)]
    [InlineData("made-up-state", false)]
    [InlineData("", false)]
    public void Only_the_three_known_states_are_live(string state, bool live) => Assert.Equal(live, SessionParts.IsLive(state));

    [Theory]
    [InlineData("running", true)]
    [InlineData("made-up-state", false)]
    public async Task The_stop_button_shows_only_for_a_live_state(string state, bool stop)
    {
        var (kit, runner, token, _) = await Start();
        await using var _ = kit;
        runner.State = state;
        var html = await (await kit.Client.SendAsync(kit.Get("/chats/" + Session.ToString("D") + "/live", token))).Content.ReadAsStringAsync();
        Assert.Equal(stop, html.Contains("chats.stop") || html.Contains("Stop session"));
    }

    [Fact]
    public async Task The_events_show_the_newest_20_first_and_more_with_all()
    {
        var (kit, _, token, _) = await Start();
        await using var _ = kit;
        var url = "/chats/" + Session.ToString("D") + "/live";
        var few = await (await kit.Client.SendAsync(kit.Get(url, token))).Content.ReadAsStringAsync();
        Assert.Contains("event number 30", few);
        Assert.Contains("event number 11", few);
        Assert.DoesNotContain("event number 10<", few);
        Assert.True(few.IndexOf("event number 30", StringComparison.Ordinal) < few.IndexOf("event number 29", StringComparison.Ordinal));
        Assert.Contains("?all=1", few);
        var all = await (await kit.Client.SendAsync(kit.Get(url + "?all=1", token))).Content.ReadAsStringAsync();
        Assert.Contains("event number 1<", all);
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000", "20261213-101500", "a-b.png", "session")]
    [InlineData("11111111-2222-3333-4444-555555555555", "", "a.png", "runId")]
    [InlineData("11111111-2222-3333-4444-555555555555", "../../etc", "a.png", "runId")]
    [InlineData("11111111-2222-3333-4444-555555555555", "20261213-101500", "../a.png", "file")]
    [InlineData("11111111-2222-3333-4444-555555555555", "20261213-101500", "A.png", "file")]
    [InlineData("11111111-2222-3333-4444-555555555555", "20261213-101500", "a.jpg", "file")]
    public async Task A_bad_picture_request_is_refused_with_the_field_and_never_reaches_the_runner(string session, string run, string file, string field)
    {
        var (kit, runner, _, admin) = await Start();
        await using var _ = kit;
        var scope = kit.App.Services.CreateAsyncScope().ServiceProvider.GetRequiredService<RequestScope>();
        scope.UseCaller(new Caller(admin, "admin", "Test Admin", Caller.DefaultLanguage, Caller.DefaultTheme, null, Guid.NewGuid(), "form-token", false));
        var result = await scope.Run(kit.App.Services.GetRequiredService<GetShot>(), new ShotInput(Guid.Parse(session), run, file), default).AsTask();
        Assert.False(result.Ok);
        Assert.Contains(field, result.Error!.Fields!.Keys);
        Assert.Equal(0, runner.ShotCalls);
        var good = await scope.Run(kit.App.Services.GetRequiredService<GetShot>(), new ShotInput(Session, "20261213-101500", "step-1.png"), default).AsTask();
        Assert.True(good.Ok);
    }
}
