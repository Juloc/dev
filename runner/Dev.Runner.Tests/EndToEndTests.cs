using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dev.Runner;
using Microsoft.AspNetCore.Builder;

namespace Dev.Runner.Tests;

/// <summary>The real runner on a free port with real tmux (own tmux server by socket) and a FAKE engine: the real claude is never started.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class EndToEndTests : IAsyncLifetime
{
    const string Key = "test-key-not-real";
    readonly string _root = Directory.CreateTempSubdirectory("runner-e2e-").FullName;
    readonly string _socket = "wbtest-" + Guid.NewGuid().ToString("N")[..8];
    WebApplication _app = null!;
    HttpClient _http = null!;
    string _accounts = "", _state = "";

    public async ValueTask InitializeAsync()
    {
        var projects = Path.Combine(_root, "projects");
        _accounts = Path.Combine(_root, "accounts");
        _state = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(projects, "demo-app"));
        Directory.CreateDirectory(Path.Combine(_accounts, "one"));
        var fake = Path.Combine(_root, "fake-claude.sh");
        File.WriteAllText(fake, "#!/bin/sh\nprintf '%s\\n' \"$@\" > \"$CLAUDE_CONFIG_DIR/args.txt\"\npwd > \"$CLAUDE_CONFIG_DIR/cwd.txt\"\nexec sleep 300\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var cfg = new RunnerConfig(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Key))).ToLowerInvariant(),
            projects, _state, _accounts, "127.0.0.1:0", fake, _socket, MaxSessions: 2);
        _app = RunnerApp.Build(cfg, "'/bin/true'", "http://127.0.0.1:0");
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
        _http.DefaultRequestHeaders.Authorization = new("Bearer", Key);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        // only the tmux server of this test (own socket)
        using var p = Process.Start(new ProcessStartInfo("tmux", ["-L", _socket, "kill-server"]) { RedirectStandardError = true });
        p?.WaitForExit(5000);
        _http.Dispose();
        Directory.Delete(_root, true);
    }

    static StringContent Body(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

    static async Task<JsonElement> J(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [Fact]
    public async Task Every_request_needs_the_key()
    {
        using var anon = new HttpClient { BaseAddress = _http.BaseAddress };
        var r = await anon.GetAsync("/v1/health");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("unauthorized", (await J(r)).GetProperty("error").GetProperty("code").GetString());
        anon.DefaultRequestHeaders.Authorization = new("Bearer", "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/v1/sessions")).StatusCode);
        Assert.True((await J(await _http.GetAsync("/v1/health"))).GetProperty("ok").GetBoolean());
        Assert.Equal("one", (await J(await _http.GetAsync("/v1/accounts"))).GetProperty("accounts")[0].GetString());
    }

    [Fact]
    public async Task Projects_lists_only_real_kebab_folders_sorted()
    {
        var projects = Path.Combine(_root, "projects");
        Directory.CreateDirectory(Path.Combine(projects, "alpha-app"));
        Directory.CreateDirectory(Path.Combine(projects, "Not_Kebab"));
        File.WriteAllText(Path.Combine(projects, "a-file"), "x");
        Directory.CreateSymbolicLink(Path.Combine(projects, "escape"), _accounts);
        var list = (await J(await _http.GetAsync("/v1/projects"))).GetProperty("projects").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(["alpha-app", "demo-app"], list);
    }

    [Fact]
    public async Task Bad_input_is_refused_with_stable_codes()
    {
        async Task<(HttpStatusCode, string)> Post(object o)
        {
            var r = await _http.PostAsync("/v1/sessions", Body(o));
            return (r.StatusCode, (await J(r)).GetProperty("error").GetProperty("code").GetString()!);
        }
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_project"), await Post(new { project = "../x", account = "one" }));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_project"), await Post(new { project = "nope", account = "one" }));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_account"), await Post(new { project = "demo-app", account = "a/b" }));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_prompt"), await Post(new { project = "demo-app", account = "one", prompt = new string('x', 8001) }));
        var big = await _http.PostAsync("/v1/sessions", new StringContent(new string(' ', 20000), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsync("/v1/sessions/not-an-id/stop", null)).StatusCode);
        Assert.Empty((await J(await _http.GetAsync("/v1/sessions"))).GetProperty("sessions").EnumerateArray());
    }

    [Fact]
    public async Task A_session_starts_in_tmux_is_listed_and_stops()
    {
        var r = await _http.PostAsync("/v1/sessions", Body(new { project = "demo-app", account = "one", prompt = "hello world", name = "first" }));
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var s = await J(r);
        var id = s.GetProperty("id").GetString()!;
        Assert.Equal("demo-app", s.GetProperty("project").GetString());

        var args = Path.Combine(_accounts, "one", "args.txt");
        for (var i = 0; i < 50 && !File.Exists(Path.Combine(_accounts, "one", "cwd.txt")); i++) await Task.Delay(100);
        var lines = File.ReadAllLines(args);
        Assert.Equal(["--session-id", id, "--name", "first", "--remote-control", "--settings", Path.Combine(_state, "settings", id + ".json"), "--", "hello world"], lines);
        Assert.Equal(Path.Combine(_root, "projects", "demo-app"), File.ReadAllText(Path.Combine(_accounts, "one", "cwd.txt")).Trim());
        Assert.True(File.Exists(Path.Combine(_state, "settings", id + ".json")));

        var list = (await J(await _http.GetAsync("/v1/sessions"))).GetProperty("sessions");
        Assert.Equal("starting", list[0].GetProperty("state").GetString());

        // a hook line, as the generated command would write it
        var transcript = Path.Combine(_state, "transcript.jsonl");
        File.WriteAllText(transcript, """{"type":"assistant","message":{"content":[{"type":"text","text":"All set."}]}}""" + "\n");
        HookRecorder.Append(_state, Guid.Parse(id), HookRecorder.BuildLine("{\"hook_event_name\":\"Stop\",\"transcript_path\":" + JsonSerializer.Serialize(transcript) + "}", DateTimeOffset.UtcNow));
        list = (await J(await _http.GetAsync("/v1/sessions"))).GetProperty("sessions");
        Assert.Equal("waiting", list[0].GetProperty("state").GetString());
        Assert.Equal("All set.", list[0].GetProperty("lastText").GetString());
        var ev = (await J(await _http.GetAsync($"/v1/sessions/{id}/events?after=0"))).GetProperty("events");
        Assert.Equal("Stop", ev[0].GetProperty("event").GetString());
        Assert.Empty((await J(await _http.GetAsync($"/v1/sessions/{id}/events?after=1"))).GetProperty("events").EnumerateArray());

        var stop = await _http.PostAsync($"/v1/sessions/{id}/stop", null);
        Assert.Equal("stopped", (await J(stop)).GetProperty("state").GetString());
        list = (await J(await _http.GetAsync("/v1/sessions"))).GetProperty("sessions");
        Assert.Equal("stopped", list[0].GetProperty("state").GetString());
    }

    [Fact]
    public async Task At_most_the_set_number_of_sessions_run()
    {
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.Created, (await _http.PostAsync("/v1/sessions", Body(new { project = "demo-app", account = "one" }))).StatusCode);
        var r = await _http.PostAsync("/v1/sessions", Body(new { project = "demo-app", account = "one" }));
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal("too_many_sessions", (await J(r)).GetProperty("error").GetProperty("code").GetString());
    }
}
