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
        try
        {
            using var p = Process.Start(new ProcessStartInfo("tmux", ["-L", _socket, "kill-server"]) { RedirectStandardError = true });
            p?.WaitForExit(5000);
        }
        catch (System.ComponentModel.Win32Exception) { /* no tmux on this machine: nothing was started, nothing to clean */ }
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
        NeedTmux();
        var r = await _http.PostAsync("/v1/sessions", Body(new { project = "demo-app", account = "one", prompt = "hello world", name = "first" }));
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var s = await J(r);
        var id = s.GetProperty("id").GetString()!;
        Assert.Equal("demo-app", s.GetProperty("project").GetString());

        var args = Path.Combine(_accounts, "one", "args.txt");
        for (var i = 0; i < 50 && !File.Exists(Path.Combine(_accounts, "one", "cwd.txt")); i++) await Task.Delay(100);
        var lines = File.ReadAllLines(args);
        Assert.Equal(["--session-id", id, "--name", "first", "--remote-control", "--settings", Path.Combine(_state, "settings", id + ".json"),
            "--mcp-config", Path.Combine(_state, "mcp", id + ".json"), "--add-dir", Path.Combine(_state, "skillhome"), "--", "hello world"], lines);
        Assert.True(File.Exists(Path.Combine(_state, "skillhome", ".claude", "skills", "neue-app", "SKILL.md")));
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
        NeedTmux();
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.Created, (await _http.PostAsync("/v1/sessions", Body(new { project = "demo-app", account = "one" }))).StatusCode);
        var r = await _http.PostAsync("/v1/sessions", Body(new { project = "demo-app", account = "one" }));
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal("too_many_sessions", (await J(r)).GetProperty("error").GetProperty("code").GetString());
    }

    // ---- the MCP endpoint ----

    /// <summary>The tests that start a session need a real tmux; a machine without one skips them (named in the result), it does not fail them.</summary>
    static readonly bool HasTmux = Environment.GetEnvironmentVariable("PATH")!.Split(':').Any(d => File.Exists(Path.Combine(d, "tmux")));
    static void NeedTmux() => Assert.SkipUnless(HasTmux, "tmux is not installed on this machine");

    async Task<(string Id, string Token)> StartSession()
    {
        NeedTmux();
        var r = await _http.PostAsync("/v1/sessions", Body(new { project = "demo-app", account = "one" }));
        var id = (await J(r)).GetProperty("id").GetString()!;
        var cfg = JsonDocument.Parse(File.ReadAllText(Path.Combine(_state, "mcp", id + ".json"))).RootElement.GetProperty("mcpServers").GetProperty("werkstatt");
        Assert.Equal($"{_http.BaseAddress!.ToString().TrimEnd('/')}/mcp/{id}", cfg.GetProperty("url").GetString());
        return (id, cfg.GetProperty("headers").GetProperty("Authorization").GetString()!["Bearer ".Length..]);
    }

    async Task<HttpResponseMessage> Rpc(string id, string? token, object msg)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/mcp/{id}") { Content = Body(msg) };
        if (token is not null) req.Headers.Authorization = new("Bearer", token);
        // the page's runner key must not open the MCP door either
        return await new HttpClient { BaseAddress = _http.BaseAddress }.SendAsync(req);
    }

    static object Call(string tool, object args, int id = 1) => new { jsonrpc = "2.0", id, method = "tools/call", @params = new { name = tool, arguments = args } };

    [Fact]
    public async Task Mcp_is_refused_without_token_with_wrong_token_with_the_runner_key_and_with_another_sessions_token()
    {
        var (a, tokenA) = await StartSession();
        var (b, tokenB) = await StartSession();
        var ping = new { jsonrpc = "2.0", id = 1, method = "ping" };
        Assert.Equal(HttpStatusCode.OK, (await Rpc(a, tokenA, ping)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Rpc(a, null, ping)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Rpc(a, "wrong", ping)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Rpc(a, Key, ping)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Rpc(a, tokenB, ping)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Rpc(Guid.NewGuid().ToString(), tokenA, ping)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Rpc("not-a-guid", tokenA, ping)).StatusCode);
        // the session's token does not open the page's API
        using var viaToken = new HttpClient { BaseAddress = _http.BaseAddress };
        viaToken.DefaultRequestHeaders.Authorization = new("Bearer", tokenA);
        Assert.Equal(HttpStatusCode.Unauthorized, (await viaToken.GetAsync("/v1/sessions")).StatusCode);
        // a stopped session's token is dead
        await _http.PostAsync($"/v1/sessions/{a}/stop", null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Rpc(a, tokenA, ping)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Rpc(b, tokenB, ping)).StatusCode);
    }

    [Fact]
    public void Only_loopback_addresses_are_local()
    {
        Assert.True(Mcp.IsLocal(IPAddress.Loopback));
        Assert.True(Mcp.IsLocal(IPAddress.IPv6Loopback));
        Assert.True(Mcp.IsLocal(IPAddress.Parse("127.0.0.1").MapToIPv6()));
        Assert.False(Mcp.IsLocal(IPAddress.Parse("192.0.2.5")));
        Assert.False(Mcp.IsLocal(IPAddress.Parse("::ffff:192.0.2.5")));
        Assert.False(Mcp.IsLocal(IPAddress.Any));
        Assert.False(Mcp.IsLocal(null));
    }

    [Fact]
    public async Task Mcp_speaks_json_rpc_and_refuses_an_unknown_method()
    {
        var (id, token) = await StartSession();
        var init = await J(await Rpc(id, token, new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { protocolVersion = "2025-06-18" } }));
        Assert.Equal("werkstatt", init.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
        var tools = (await J(await Rpc(id, token, new { jsonrpc = "2.0", id = 2, method = "tools/list" }))).GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).Order().ToArray();
        Assert.Equal(["ask", "check_run", "install_request", "kit_lookup", "plan_set", "progress", "rule_lookup", "screenshot", "step_update", "update_request", "version_save"], tools);
        var unknown = await J(await Rpc(id, token, new { jsonrpc = "2.0", id = 3, method = "nope/nothing" }));
        Assert.Equal(-32601, unknown.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(3, unknown.GetProperty("id").GetInt32());
        Assert.Equal(-32602, (await J(await Rpc(id, token, Call("rm_rf", new { })))).GetProperty("error").GetProperty("code").GetInt32());
        using var bad = new HttpRequestMessage(HttpMethod.Post, $"/mcp/{id}") { Content = new StringContent("{nope", Encoding.UTF8, "application/json") };
        bad.Headers.Authorization = new("Bearer", token);
        Assert.Equal(-32700, (await J(await _http.SendAsync(bad))).GetProperty("error").GetProperty("code").GetInt32());
        // a notification gets no answer
        Assert.Equal(HttpStatusCode.Accepted, (await Rpc(id, token, new { jsonrpc = "2.0", method = "notifications/initialized" })).StatusCode);
    }

    [Fact]
    public async Task Plan_steps_and_progress_reach_the_work_view_and_the_events()
    {
        var (id, token) = await StartSession();
        await Rpc(id, token, Call("plan_set", new { steps = new[] { new { id = "one", title = "First" }, new { id = "two", title = "Second" } } }));
        await Rpc(id, token, Call("step_update", new { id = "one", state = "running", note = "go" }));
        await Rpc(id, token, Call("progress", new { text = new string('x', 300) }));
        var work = await J(await _http.GetAsync($"/v1/sessions/{id}/work"));
        Assert.Equal("running", work.GetProperty("plan")[0].GetProperty("state").GetString());
        Assert.Equal("waiting", work.GetProperty("plan")[1].GetProperty("state").GetString());
        Assert.Equal(200, work.GetProperty("live").GetProperty("text").GetString()!.Length);
        var events = (await J(await _http.GetAsync($"/v1/sessions/{id}/events?after=0"))).GetProperty("events").EnumerateArray().Select(e => e.GetProperty("event").GetString()).ToArray();
        Assert.Equal(["Werkstatt.plan", "Werkstatt.step", "Werkstatt.progress"], events);
        // wrong input comes back as a tool error, not as a crash
        var bad = await J(await Rpc(id, token, Call("step_update", new { id = "one", state = "flying" })));
        Assert.True(bad.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"/v1/sessions/{Guid.NewGuid()}/work")).StatusCode);
    }

    [Fact]
    public async Task Work_wait_is_checked_and_a_change_wakes_it()
    {
        var (id, token) = await StartSession();
        foreach (var bad in new[] { "0", "26", "-1" })
        {
            var r = await _http.GetAsync($"/v1/sessions/{id}/work?after=0&wait={bad}");
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Equal("invalid_wait", (await J(r)).GetProperty("error").GetProperty("code").GetString());
        }
        var rev = (await J(await _http.GetAsync($"/v1/sessions/{id}/work"))).GetProperty("rev").GetInt64();
        var wait = _http.GetAsync($"/v1/sessions/{id}/work?after={rev}&wait=20");
        await Task.Delay(200);
        Assert.False(wait.IsCompleted);
        await Rpc(id, token, Call("progress", new { text = "hello" }));
        var work = await J(await wait.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(work.GetProperty("rev").GetInt64() > rev);
    }

    [Fact]
    public async Task Ask_holds_until_the_answer_arrives_and_returns_it()
    {
        var (id, token) = await StartSession();
        var ask = Rpc(id, token, Call("ask", new { mode = "plain", questions = new[] { new { id = "q1", text = "Which colour?", choices = new[] { "red", "blue" }, recommended = "blue" } } }));
        JsonElement work = default;
        for (var i = 0; i < 100; i++)
        {
            work = await J(await _http.GetAsync($"/v1/sessions/{id}/work"));
            if (work.GetProperty("questions").GetArrayLength() > 0) break;
            await Task.Delay(50);
        }
        Assert.False(ask.IsCompleted);
        Assert.Equal("blue", work.GetProperty("questions")[0].GetProperty("recommended").GetString());
        // refused: an unknown question, a choice that is not offered
        var unknown = await _http.PostAsync($"/v1/sessions/{id}/answers", Body(new { questionId = "nope", text = "x" }));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("unknown_question", (await J(unknown)).GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsync($"/v1/sessions/{id}/answers", Body(new { questionId = "q1", choice = "green" }))).StatusCode);
        Assert.False(ask.IsCompleted);
        Assert.Equal(HttpStatusCode.OK, (await _http.PostAsync($"/v1/sessions/{id}/answers", Body(new { questionId = "q1", choice = "red" }))).StatusCode);
        var result = await J(await ask);
        var text = JsonDocument.Parse(result.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        Assert.False(text.GetProperty("timedOut").GetBoolean());
        Assert.Equal("red", text.GetProperty("answers")[0].GetProperty("answer").GetString());
        // answered once: a second answer is refused
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsync($"/v1/sessions/{id}/answers", Body(new { questionId = "q1", text = "again" }))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await new HttpClient { BaseAddress = _http.BaseAddress }.PostAsync($"/v1/sessions/{id}/answers", Body(new { questionId = "q1", text = "x" }))).StatusCode);
    }

    [Fact]
    public async Task Requests_are_settled_by_the_page_only_with_the_key_and_only_once()
    {
        var (id, token) = await StartSession();
        var say = await J(await Rpc(id, token, Call("install_request", new { app = "my-app" })));
        Assert.Contains("nothing happens", say.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
        var work = await J(await _http.GetAsync($"/v1/sessions/{id}/work"));
        var rid = work.GetProperty("requests")[0].GetProperty("id").GetString()!;
        var anon = new HttpClient { BaseAddress = _http.BaseAddress };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync($"/v1/sessions/{id}/requests/{rid}", Body(new { state = "confirmed" }))).StatusCode);
        anon.DefaultRequestHeaders.Authorization = new("Bearer", token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync($"/v1/sessions/{id}/requests/{rid}", Body(new { state = "confirmed" }))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsync($"/v1/sessions/{id}/requests/nope", Body(new { state = "confirmed" }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsync($"/v1/sessions/{id}/requests/{rid}", Body(new { state = "open" }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.PostAsync($"/v1/sessions/{id}/requests/{rid}", Body(new { state = "confirmed" }))).StatusCode);
        var again = await _http.PostAsync($"/v1/sessions/{id}/requests/{rid}", Body(new { state = "declined" }));
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.Equal("unknown_request", (await J(again)).GetProperty("error").GetProperty("code").GetString());
    }
}
