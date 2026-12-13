using System.Net;
using System.Security.Cryptography;
using System.Text;
using Dev.Runner;
using Microsoft.AspNetCore.Builder;

namespace Dev.Runner.Tests;

/// <summary>The tool screenshot without a browser: a stub script stands in for devq and the walkthrough and writes fake png files.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class ShotLogicTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("shots-").FullName;
    string State => Path.Combine(_root, "state");
    public void Dispose() => Directory.Delete(_root, true);

    string Stub(string body)
    {
        var path = Path.Combine(_root, "stub-" + Guid.NewGuid().ToString("N")[..6] + ".sh");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    ShotTools Tools(string stub, TimeSpan? limit = null, TimeProvider? clock = null) => new(new ShotSettings(stub, limit), State, clock ?? TimeProvider.System);

    static readonly ShotPage[] One = [new("home", "/")];

    static string Code(Func<Task> a) => Assert.ThrowsAsync<ApiException>(a).GetAwaiter().GetResult().Code;

    // stub: $1=bash $2=script $3=--pictures $4=folder $5=pages
    const string Writes = "echo \"$@\" > \"$4/../args.txt\"; touch \"$4/home-375.png\" \"$4/home-1440-dark.png\" \"$4/home-1440.png\"";

    [Fact]
    public async Task The_command_has_the_exact_argument_list_with_the_pages_in_one_argument()
    {
        var session = Guid.NewGuid();
        var run = await Tools(Stub(Writes)).Take(session, _root, [new("home", "/"), new("item-list", "/items?x")], default);
        Assert.True(run.Ok);
        var args = File.ReadAllText(Path.Combine(State, "shots", session.ToString("D"), "args.txt")).Trim();
        Assert.Equal($"bash base/tools/walkthrough.sh --pictures {Path.Combine(State, "shots", session.ToString("D"), run.Id)} home=/ item-list=/items?x", args);
        Assert.Matches(@"^\d{8}-\d{6}$", run.Id);
        Assert.Equal(["home-1440-dark.png", "home-1440.png", "home-375.png"], run.Files);
    }

    [Fact]
    public void The_argv_starts_with_the_configured_words()
    {
        var argv = new ShotTools(new ShotSettings(), State, TimeProvider.System).Argv("/f", [new("a", "/a"), new("b", "/b")]);
        Assert.Equal(["devq", "nice", "-n", "10", "bash", "base/tools/walkthrough.sh", "--pictures", "/f", "a=/a b=/b"], argv);
    }

    [Theory]
    [InlineData("Home", "/")]
    [InlineData("home_page", "/")]
    [InlineData("-home", "/")]
    [InlineData("", "/")]
    [InlineData("home", "items")]
    [InlineData("home", "/a/../b")]
    [InlineData("home", "/a b")]
    [InlineData("home", "/a\"b")]
    [InlineData("home", "/a'b")]
    [InlineData("home", "/a\tb")]
    [InlineData("home", "/a=b")]
    [InlineData("home", "//evil.example.com")]
    [InlineData("home", "")]
    public void Bad_pages_are_refused(string name, string path)
    {
        var ex = Assert.Throws<ApiException>(() => ShotTools.Validate([new(name, path)]));
        Assert.Equal("invalid_input", ex.Code);
    }

    [Fact]
    public void Too_long_names_paths_and_too_many_or_no_pages_are_refused()
    {
        Assert.Throws<ApiException>(() => ShotTools.Validate([new(new string('a', 41), "/")]));
        Assert.Throws<ApiException>(() => ShotTools.Validate([new("a", "/" + new string('a', 200))]));
        Assert.Throws<ApiException>(() => ShotTools.Validate([]));
        Assert.Throws<ApiException>(() => ShotTools.Validate(null));
        Assert.Throws<ApiException>(() => ShotTools.Validate([new("a", "/"), new("a", "/b")]));
        Assert.Throws<ApiException>(() => ShotTools.Validate([.. Enumerable.Range(0, 9).Select(i => new ShotPage("p" + i, "/"))]));
        Assert.Equal(8, ShotTools.Validate([.. Enumerable.Range(0, 8).Select(i => new ShotPage("p" + i, "/"))]).Count);
        Assert.Throws<ApiException>(() => ShotTools.Validate([new(null, "/")]));
    }

    [Fact]
    public async Task Exit_3_is_cannot_run()
    {
        var run = await Tools(Stub("echo no chromium; exit 3")).Take(Guid.NewGuid(), _root, One, default);
        Assert.False(run.Ok);
        Assert.Equal("cannot_run", run.Error);
    }

    [Fact]
    public async Task Another_failure_gives_the_last_20_lines()
    {
        var run = await Tools(Stub("i=1; while [ $i -le 30 ]; do echo line$i; i=$((i+1)); done; exit 2")).Take(Guid.NewGuid(), _root, One, default);
        Assert.False(run.Ok);
        var lines = run.Error!.Split('\n');
        Assert.Equal(20, lines.Length);
        Assert.Equal("line11", lines[0]);
        Assert.Equal("line30", lines[^1]);
    }

    [Fact]
    public async Task A_timeout_kills_the_run_and_reports()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var run = await Tools(Stub("exec sleep 60"), TimeSpan.FromMilliseconds(400)).Take(Guid.NewGuid(), _root, One, default);
        Assert.False(run.Ok);
        Assert.Contains("stopped after", run.Error);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_second_parallel_run_of_the_session_is_refused()
    {
        var tools = Tools(Stub("sleep 1; " + Writes));
        var session = Guid.NewGuid();
        var first = tools.Take(session, _root, One, default);
        await Task.Delay(300);
        Assert.Equal("shot_running", Code(() => tools.Take(session, _root, One, default)));
        Assert.True((await first).Ok);
        Assert.True((await tools.Take(session, _root, One, default)).Ok);   // free again
    }

    [Fact]
    public async Task Only_the_newest_ten_runs_stay_on_disk()
    {
        var clock = new Tick(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
        var tools = Tools(Stub(Writes), clock: clock);
        var session = Guid.NewGuid();
        var ids = new List<string>();
        for (var i = 0; i < 12; i++) { ids.Add((await tools.Take(session, _root, One, default)).Id); clock.Add(TimeSpan.FromMinutes(1)); }
        var dirs = Directory.GetDirectories(Path.Combine(State, "shots", session.ToString("D"))).Select(Path.GetFileName).Order().ToList();
        Assert.Equal(10, dirs.Count);
        Assert.Equal(ids.Skip(2), dirs);
    }

    sealed class Tick(DateTimeOffset start) : TimeProvider
    {
        DateTimeOffset _now = start;
        public void Add(TimeSpan t) => _now += t;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    [Fact]
    public async Task The_work_view_lists_the_runs_and_keeps_ten()
    {
        var work = new SessionWork(Guid.NewGuid(), State, TimeSpan.FromSeconds(5), new Tick(DateTimeOffset.UtcNow),
            new BuildContext(_root, new BuildSettings(), new ShotSettings(Stub(Writes))));
        for (var i = 0; i < 12; i++) await work.ShotAsync(One, default);
        var view = work.View();
        Assert.Equal(10, view.Shots.Count);
        Assert.True(view.Shots[0].Ok);
        Assert.Equal(["home-1440-dark.png", "home-1440.png", "home-375.png"], view.Shots[0].Files);
    }

    [Fact]
    public void The_settings_come_from_the_environment()
    {
        Assert.Equal("devq nice -n 10", ShotSettings.FromEnvironment(_ => null).Command);
        Assert.Equal(TimeSpan.FromMinutes(20), ShotSettings.FromEnvironment(_ => null).Limit);
        var s = ShotSettings.FromEnvironment(k => k == "RUNNER_SHOT_CMD" ? "/bin/x" : "7");
        Assert.Equal("/bin/x", s.Command);
        Assert.Equal(TimeSpan.FromMinutes(7), s.Limit);
        Assert.Throws<InvalidOperationException>(() => ShotSettings.FromEnvironment(k => k == "RUNNER_SHOT_TIMEOUT_MINUTES" ? "61" : null));
        Assert.Throws<InvalidOperationException>(() => ShotSettings.FromEnvironment(k => k == "RUNNER_SHOT_TIMEOUT_MINUTES" ? "0" : null));
    }

    [Fact]
    public void The_resolver_refuses_path_tricks_and_links()
    {
        var session = Guid.NewGuid();
        var dir = Path.Combine(State, "shots", session.ToString("D"), "20261213-100000");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "home-375.png"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(_root, "secret.png"), "x");
        File.CreateSymbolicLink(Path.Combine(dir, "link.png"), Path.Combine(_root, "secret.png"));
        Assert.NotNull(ShotTools.Resolve(State, session, "20261213-100000", "home-375.png"));
        Assert.Null(ShotTools.Resolve(State, session, "20261213-100000", "link.png"));
        Assert.Null(ShotTools.Resolve(State, session, "20261213-100000", "missing.png"));
        Assert.Null(ShotTools.Resolve(State, session, "..", "home-375.png"));
        Assert.Null(ShotTools.Resolve(State, session, "20261213-100000", "../x.png"));
        Assert.Null(ShotTools.Resolve(State, session, "20261213-100000", "Home.PNG"));
        Assert.Null(ShotTools.Resolve(State, Guid.NewGuid(), "20261213-100000", "home-375.png"));
    }
}

/// <summary>GET /v1/sessions/{id}/shots/{runId}/{file} on the real runner app (no tmux needed).</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class ShotRouteTests : IAsyncLifetime
{
    const string Key = "test-key-not-real";
    readonly string _root = Directory.CreateTempSubdirectory("shot-route-").FullName;
    readonly Guid _session = Guid.NewGuid();
    WebApplication _app = null!;
    HttpClient _http = null!;

    public async ValueTask InitializeAsync()
    {
        var cfg = new RunnerConfig(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Key))).ToLowerInvariant(),
            Path.Combine(_root, "p"), Path.Combine(_root, "state"), Path.Combine(_root, "a"), "127.0.0.1:0", "claude", Guid.NewGuid().ToString("N")[..8]);
        var dir = Path.Combine(cfg.StateDir, "shots", _session.ToString("D"), "20261213-100000");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "home-375.png"), [0x89, 0x50, 0x4E, 0x47]);
        File.WriteAllText(Path.Combine(_root, "secret.png"), "secret");
        _app = RunnerApp.Build(cfg, "'/bin/true'", "http://127.0.0.1:0");
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
        _http.DefaultRequestHeaders.Authorization = new("Bearer", Key);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        _http.Dispose();
        Directory.Delete(_root, true);
    }

    string Url(string run, string file, string? session = null) => $"/v1/sessions/{session ?? _session.ToString("D")}/shots/{run}/{file}";

    [Fact]
    public async Task A_picture_is_served_with_the_key_and_not_without()
    {
        var ok = await _http.GetAsync(Url("20261213-100000", "home-375.png"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("image/png", ok.Content.Headers.ContentType!.MediaType);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], await ok.Content.ReadAsByteArrayAsync());
        using var anon = new HttpClient { BaseAddress = _http.BaseAddress };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(Url("20261213-100000", "home-375.png"))).StatusCode);
    }

    [Theory]
    [InlineData("2026121-100000", "home-375.png")]
    [InlineData("20261213-100000", "Home-375.png")]
    [InlineData("20261213-100000", "home-375.jpg")]
    [InlineData("20261213-100000", "home_375.png")]
    [InlineData("20261213-100000", "..%2Fx.png")]
    [InlineData("..%2F..", "secret.png")]
    [InlineData("%2e%2e", "secret.png")]
    [InlineData("20261213-100000", "missing.png")]
    public async Task Bad_run_ids_file_names_and_tricks_give_404(string run, string file)
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync(Url(run, file))).StatusCode);
    }

    [Fact]
    public async Task Another_or_a_bad_session_id_gives_404()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync(Url("20261213-100000", "home-375.png", Guid.NewGuid().ToString("D")))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync(Url("20261213-100000", "home-375.png", "..%2F"))).StatusCode);
    }
}
