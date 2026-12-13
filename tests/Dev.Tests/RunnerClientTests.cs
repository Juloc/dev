using System.Net;
using System.Text;
using Dev.Integrations.Runner;

namespace Dev.Tests;

/// <summary>The client of the runner against a made-up HttpMessageHandler: the key only in the Authorization header, the time limit, the cap, no redirect and the mapping of every failure to a stable code, with the key never in a message.</summary>
public class RunnerClientTests
{
    private const string Key = "secret-key-value-not-real";
    private static readonly RunnerAccess Access = new("http://192.0.2.10:8780", Key);

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen { get; } = [];
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add(request);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            return await answer(request, ct);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static (RunnerClient Client, Handler Handler) Make(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer)
    {
        var handler = new Handler(answer);
        return (new RunnerClient(new Factory(handler)), handler);
    }

    [Fact]
    public async Task The_key_goes_only_into_the_authorization_header()
    {
        var (client, handler) = Make((_, _) => Task.FromResult(Json("""{"ok":true,"version":"1.2.3"}""")));
        var reply = await client.HealthAsync(Access, default);
        Assert.True(reply.Ok);
        Assert.Equal("1.2.3", reply.Value);
        var request = Assert.Single(handler.Seen);
        Assert.Equal("Bearer " + Key, request.Headers.Authorization!.ToString());
        Assert.DoesNotContain(Key, request.RequestUri!.ToString());
        Assert.DoesNotContain(Key, Assert.Single(handler.Bodies));
        Assert.Equal("http://192.0.2.10:8780/v1/health", request.RequestUri.ToString());
    }

    [Fact]
    public async Task The_calls_read_the_lists_and_send_the_start_as_json()
    {
        var id = Guid.NewGuid();
        var (client, handler) = Make((r, _) => Task.FromResult(r.RequestUri!.AbsolutePath switch
        {
            "/v1/projects" => Json("""{"projects":["alpha","beta"]}"""),
            "/v1/accounts" => Json("""{"accounts":["one"]}"""),
            "/v1/sessions" when r.Method == HttpMethod.Post => Json($$"""{"id":"{{id}}","project":"alpha","account":"one","name":"n","state":"starting","started":"2026-12-12T10:00:00+00:00","lastEvent":null,"lastText":""}""", HttpStatusCode.Created),
            "/v1/sessions" => Json($$"""{"sessions":[{"id":"{{id}}","project":"alpha","account":"one","name":"n","state":"running","started":"2026-12-12T10:00:00+00:00","lastEvent":null,"lastText":"hi"}]}"""),
            _ => Json($$"""{"events":[{"n":3,"time":"2026-12-12T10:01:00+00:00","event":"Stop","tool":null,"text":"done"}]}"""),
        }));
        Assert.Equal(["alpha", "beta"], (await client.ProjectsAsync(Access, default)).Value);
        Assert.Equal(["one"], (await client.AccountsAsync(Access, default)).Value);
        var sessions = (await client.SessionsAsync(Access, default)).Value!;
        Assert.Equal("running", sessions[0].State);
        Assert.Equal("hi", sessions[0].LastText);
        var started = await client.StartAsync(Access, new StartSessionInput("alpha", "one", "do it", "n"), default);
        Assert.Equal(id, started.Value!.Id);
        Assert.Contains("\"project\":\"alpha\"", Assert.Single(handler.Bodies, b => b.Length > 0));
        var events = (await client.EventsAsync(Access, id, -5, default)).Value!;
        Assert.Equal(3, events[0].N);
        Assert.Contains("after=0", handler.Seen[^1].RequestUri!.Query);
    }

    [Fact]
    public async Task Work_and_answer_calls_are_read_and_sent_and_an_unknown_question_is_typed()
    {
        var id = Guid.NewGuid();
        var (client, handler) = Make((r, _) => Task.FromResult(r.Method == HttpMethod.Get
            ? Json("""{"plan":[{"id":"a","title":"A","state":"running","note":""}],"live":{"text":"busy","time":"2026-12-12T10:00:00+00:00"},"questions":[{"id":"q1","text":"Which?","choices":["x","y"],"recommended":"y","mode":"plain","asked":"2026-12-12T10:00:00+00:00"}]}""")
            : r.Content!.ReadAsStringAsync().Result.Contains("gone") ? Json("""{"error":{"code":"unknown_question","message":"m"}}""", HttpStatusCode.NotFound) : Json("""{"ok":true}""")));
        var work = (await client.WorkAsync(Access, id, default)).Value!;
        Assert.Equal("running", work.Plan[0].State);
        Assert.Equal("busy", work.Live);
        Assert.Equal("y", work.Questions[0].Recommended);
        Assert.True((await client.AnswerAsync(Access, id, "q1", "x", null, default)).Ok);
        Assert.Contains("\"questionId\":\"q1\"", handler.Bodies[^1]);
        var gone = await client.AnswerAsync(Access, id, "gone", null, "t", default);
        Assert.Equal("unknown_question", gone.Detail);
        Assert.Equal("runner_question_gone", Dev.Sessions.RunnerErrors.From(gone).Code);
    }

    [Fact]
    public async Task Work_carries_the_checks_and_versions_and_an_older_runner_gives_none()
    {
        var (client, _) = Make((_, _) => Task.FromResult(Json("""{"plan":[],"live":{"text":"","time":null},"questions":[],"checks":[{"time":"2026-12-13T10:00:00+00:00","green":false,"seconds":42,"full":false,"timedOut":false,"lines":["x FAIL"],"log":"a.log"}],"versions":[{"time":"2026-12-13T10:05:00+00:00","hash":"abc1234","message":"step 1","branch":"step-1"}]}""")));
        var work = (await client.WorkAsync(Access, Guid.NewGuid(), default)).Value!;
        Assert.False(work.Checks![0].Green);
        Assert.Equal(42, work.Checks[0].Seconds);
        Assert.Equal("x FAIL", work.Checks[0].Lines[0]);
        Assert.Equal("abc1234", work.Versions![0].Hash);
        var (old, _) = Make((_, _) => Task.FromResult(Json("""{"plan":[],"live":{"text":""},"questions":[]}""")));
        var oldWork = (await old.WorkAsync(Access, Guid.NewGuid(), default)).Value!;
        Assert.Empty(oldWork.Checks!);
        Assert.Empty(oldWork.Versions!);
    }

    [Fact]
    public async Task Work_carries_the_picture_runs_and_a_picture_is_fetched_with_the_key_and_capped()
    {
        var id = Guid.NewGuid();
        var (client, handler) = Make((r, _) => Task.FromResult(r.RequestUri!.AbsolutePath.EndsWith("/work")
            ? Json("""{"plan":[],"live":{"text":""},"questions":[],"shots":[{"id":"20261213-100000","time":"2026-12-13T10:00:00+00:00","ok":true,"error":null,"files":["home-375.png","../bad.png"]}]}""")
            : r.RequestUri.AbsolutePath.EndsWith("big.png") ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[RunnerClient.MaxShotBytes + 1]) }
            : r.RequestUri.AbsolutePath.EndsWith("gone.png") ? Json("{}", HttpStatusCode.NotFound)
            : r.RequestUri.AbsolutePath.EndsWith("text.png") ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("<html>not a picture</html>"u8.ToArray()) }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Png) }));
        var shot = (await client.WorkAsync(Access, id, default)).Value!.Shots!.Single();
        Assert.True(shot.Ok);
        Assert.Equal(["home-375.png"], shot.Files);
        var png = await client.ShotAsync(Access, id, "20261213-100000", "home-375.png", default);
        Assert.Equal(Png, png.Value);
        Assert.Equal(RunnerCodes.BadAnswer, (await client.ShotAsync(Access, id, "20261213-100000", "text.png", default)).Code);   // not a PNG: refused
        Assert.Equal("Bearer " + Key, handler.Seen[^1].Headers.Authorization!.ToString());
        Assert.Equal($"http://192.0.2.10:8780/v1/sessions/{id:D}/shots/20261213-100000/home-375.png", handler.Seen[^1].RequestUri!.ToString());
        Assert.Equal(RunnerCodes.TooLarge, (await client.ShotAsync(Access, id, "20261213-100000", "big.png", default)).Code);
        Assert.Equal(RunnerCodes.Refused, (await client.ShotAsync(Access, id, "20261213-100000", "gone.png", default)).Code);
        var calls = handler.Seen.Count;
        Assert.False((await client.ShotAsync(Access, id, "../x", "a.png", default)).Ok);
        Assert.False((await client.ShotAsync(Access, id, "20261213-100000", "../a.png", default)).Ok);
        Assert.Equal(calls, handler.Seen.Count);   // a bad name never leaves the app
        var (old, _) = Make((_, _) => Task.FromResult(Json("""{"plan":[],"live":{"text":""},"questions":[]}""")));
        Assert.Empty((await old.WorkAsync(Access, id, default)).Value!.Shots!);
    }

    [Fact]
    public void An_answer_needs_a_choice_or_a_text_within_limits()
    {
        var s = Guid.NewGuid();
        Assert.Null(new Dev.Work.AnswerInput(s, "q1", "x", null).Check().Error);
        Assert.Null(new Dev.Work.AnswerInput(s, "q1", null, "free").Check().Error);
        Assert.NotNull(new Dev.Work.AnswerInput(s, "q1", null, null).Check().Error);
        Assert.NotNull(new Dev.Work.AnswerInput(s, "Q 1", "x", null).Check().Error);
        Assert.NotNull(new Dev.Work.AnswerInput(s, "q1", null, new string('x', 2001)).Check().Error);
        Assert.NotNull(new Dev.Work.AnswerInput(Guid.Empty, "q1", "x", null).Check().Error);
    }

    [Fact]
    public async Task A_call_that_takes_longer_than_five_seconds_is_runner_offline()
    {
        var (client, _) = Make(async (_, ct) => { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return Json("{}"); });
        // the limit is five seconds of real time: the test waits for it on purpose
        var reply = await client.HealthAsync(Access, default);
        Assert.Equal(RunnerCodes.Offline, reply.Code);
    }

    [Fact]
    public async Task An_answer_over_the_cap_is_refused_not_held()
    {
        var big = new string('a', RunnerClient.MaxAnswerBytes + 10);
        var (client, _) = Make((_, _) => Task.FromResult(Json("{\"x\":\"" + big + "\"}")));
        Assert.Equal(RunnerCodes.TooLarge, (await client.SessionsAsync(Access, default)).Code);
    }

    [Theory]
    [InlineData(401, "unauthorized", RunnerCodes.Denied)]
    [InlineData(400, "invalid_project", RunnerCodes.Refused)]
    [InlineData(409, "too_many_sessions", RunnerCodes.Refused)]
    [InlineData(500, "internal", RunnerCodes.Offline)]
    public async Task A_status_of_the_runner_becomes_a_stable_code(int status, string code, string expected)
    {
        var (client, _) = Make((_, _) => Task.FromResult(Json($$$"""{"error":{"code":"{{{code}}}","message":"text with {{{Key}}} inside"}}""", (HttpStatusCode)status)));
        var reply = await client.StartAsync(Access, new StartSessionInput("a", "b", "", ""), default);
        Assert.Equal(expected, reply.Code);
        Assert.Equal(code, reply.Detail);
        Assert.DoesNotContain(Key, reply.Code + reply.Detail);
    }

    [Fact]
    public async Task A_network_failure_and_bad_json_never_throw_and_never_carry_the_key()
    {
        var (down, _) = Make((_, _) => throw new HttpRequestException("could not connect with " + Key));
        var reply = await down.HealthAsync(Access, default);
        Assert.Equal(RunnerCodes.Offline, reply.Code);
        Assert.DoesNotContain(Key, reply.Code + reply.Detail);
        var (bad, _) = Make((_, _) => Task.FromResult(Json("not json")));
        Assert.Equal(RunnerCodes.BadAnswer, (await bad.HealthAsync(Access, default)).Code);
        var (wrong, _) = Make((_, _) => Task.FromResult(Json("""{"sessions":5}""")));
        Assert.Equal(RunnerCodes.BadAnswer, (await wrong.SessionsAsync(Access, default)).Code);
    }

    [Fact]
    public async Task A_bad_address_or_key_is_not_set_and_nothing_is_sent()
    {
        var (client, handler) = Make((_, _) => Task.FromResult(Json("{}")));
        Assert.Equal(RunnerCodes.NotSet, (await client.HealthAsync(new RunnerAccess("ftp://192.0.2.10", Key), default)).Code);
        Assert.Equal(RunnerCodes.NotSet, (await client.HealthAsync(new RunnerAccess("http://192.0.2.10", "line\nbreak"), default)).Code);
        Assert.Empty(handler.Seen);
    }

    [Fact]
    public void The_access_record_never_prints_the_key()
    {
        Assert.DoesNotContain(Key, Access.ToString());
        Assert.DoesNotContain(Key, new Dev.Sessions.RunnerKeyMade(Key, "abc").ToString());
    }

    [Fact]
    public async Task Io_and_invalid_operation_failures_become_offline_without_the_key()
    {
        var (io, _) = Make((_, _) => throw new IOException("broken with " + Key));
        var a = await io.HealthAsync(Access, default);
        Assert.Equal(RunnerCodes.Offline, a.Code);
        Assert.DoesNotContain(Key, a.Code + a.Detail);
        var (op, _) = Make((_, _) => throw new InvalidOperationException("bad " + Key));
        var b = await op.HealthAsync(Access, default);
        Assert.Equal(RunnerCodes.Offline, b.Code);
        Assert.DoesNotContain(Key, b.Code + b.Detail);
    }

    [Theory]
    [InlineData("""{"events":[{"n":1,"event":"a"},{"n":1,"event":"b"}]}""")]
    [InlineData("""{"events":[{"n":3,"event":"a"},{"n":2,"event":"b"}]}""")]
    [InlineData("""{"events":[{"n":-1,"event":"a"}]}""")]
    [InlineData("""{"events":[{"n":2147483648,"event":"a"}]}""")]
    [InlineData("""{"events":[{"n":0,"event":"a"}]}""")]
    public async Task A_page_of_events_whose_numbers_do_not_rise_or_fit_is_a_bad_answer(string body)
    {
        var (client, _) = Make((_, _) => Task.FromResult(Json(body)));
        Assert.Equal(RunnerCodes.BadAnswer, (await client.EventsAsync(Access, Guid.NewGuid(), 0, default)).Code);
    }

    [Fact]
    public async Task A_page_of_events_must_start_above_the_number_asked_for()
    {
        var (client, _) = Make((_, _) => Task.FromResult(Json("""{"events":[{"n":5,"event":"a"},{"n":6,"event":"b"}]}""")));
        Assert.True((await client.EventsAsync(Access, Guid.NewGuid(), 4, default)).Ok);
        Assert.Equal(RunnerCodes.BadAnswer, (await client.EventsAsync(Access, Guid.NewGuid(), 5, default)).Code);
    }

    [Theory]
    [InlineData("169.254.169.254", false)]
    [InlineData("169.254.0.1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("0.1.2.3", false)]
    [InlineData("::", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("::ffff:169.254.169.254", false)]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("192.168.1.5", true)]
    [InlineData("192.0.2.10", true)]
    [InlineData("fd12::1", true)]
    public void The_guard_refuses_link_local_unspecified_and_multicast_only(string address, bool allowed) =>
        Assert.Equal(allowed, RunnerGuard.Allowed(System.Net.IPAddress.Parse(address)));

    [Fact]
    public async Task The_guarded_connection_refuses_a_link_local_address_and_reaches_loopback()
    {
        using var handler = RunnerGuard.CreateHandler();
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("http://169.254.169.254/"));

        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var serve = Task.Run(async () =>
            {
                using var socket = await listener.AcceptTcpClientAsync();
                var stream = socket.GetStream();
                var buffer = new byte[4096];
                _ = await stream.ReadAsync(buffer);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"));
            });
            Assert.Equal("ok", await http.GetStringAsync($"http://127.0.0.1:{port}/"));
            await serve;
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task Work_carries_the_install_requests_and_settling_posts_only_a_checked_id_with_the_key()
    {
        var id = Guid.NewGuid();
        var (client, handler) = Make((r, _) => Task.FromResult(r.Method == HttpMethod.Get
            ? Json("""{"plan":[],"live":{"text":"","time":null},"questions":[],"requests":[{"id":"r1a2b","kind":"install","app":"my-app","asked":"2026-12-13T10:00:00+00:00","state":"open"},{"id":"bad id","kind":"install","app":"x","state":"open"},{"id":"r2","kind":"wipe","app":"x","state":"open"},{"id":"r3","kind":"update","app":"../x","state":"open"}]}""")
            : r.RequestUri!.AbsolutePath.EndsWith("/gone") ? Json("""{"error":{"code":"unknown_request","message":"m"}}""", HttpStatusCode.NotFound) : Json("""{"id":"r1a2b","state":"confirmed"}""")));
        var work = (await client.WorkAsync(Access, id, default)).Value!;
        var request = Assert.Single(work.Requests!);
        Assert.Equal(("r1a2b", "install", "my-app", "open"), (request.Id, request.Kind, request.App, request.State));
        Assert.True((await client.SettleRequestAsync(Access, id, "r1a2b", true, default)).Ok);
        Assert.Contains("\"state\":\"confirmed\"", handler.Bodies[^1]);
        Assert.Equal($"/v1/sessions/{id:D}/requests/r1a2b", handler.Seen[^1].RequestUri!.AbsolutePath);
        Assert.Equal("Bearer", handler.Seen[^1].Headers.Authorization!.Scheme);
        var calls = handler.Seen.Count;
        Assert.False((await client.SettleRequestAsync(Access, id, "../x", true, default)).Ok);
        Assert.Equal(calls, handler.Seen.Count);   // a bad id is refused before any call
        var gone = await client.SettleRequestAsync(Access, id, "gone", false, default);
        Assert.Equal("unknown_request", gone.Detail);
        Assert.Equal("runner_request_gone", Dev.Sessions.RunnerErrors.From(gone).Code);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[1,2]")]
    [InlineData("[{\"ok\":true}]")]
    [InlineData("\"text\"")]
    [InlineData("42")]
    [InlineData("null")]
    [InlineData("")]
    public async Task A_body_that_is_not_a_json_object_is_a_bad_answer_and_nothing_is_thrown(string body)
    {
        var (client, _) = Make((_, _) => Task.FromResult(Json(body)));
        var id = Guid.NewGuid();
        Assert.Equal(RunnerCodes.BadAnswer, (await client.HealthAsync(Access, default)).Code);
        Assert.Equal(RunnerCodes.BadAnswer, (await client.ProjectsAsync(Access, default)).Code);
        Assert.Equal(RunnerCodes.BadAnswer, (await client.SessionsAsync(Access, default)).Code);
        Assert.Equal(RunnerCodes.BadAnswer, (await client.WorkAsync(Access, id, default)).Code);
        Assert.Equal(RunnerCodes.BadAnswer, (await client.EventsAsync(Access, id, 0, default)).Code);
        Assert.Equal(RunnerCodes.BadAnswer, (await client.SettleRequestAsync(Access, id, "r1", true, default)).Code);
        Assert.Equal(RunnerCodes.BadAnswer, (await client.ToolsAsync(Access, default)).Code);
    }

    [Fact]
    public async Task Arrays_and_fields_of_the_wrong_kind_are_skipped_not_thrown()
    {
        var (client, _) = Make((r, _) => Task.FromResult(r.RequestUri!.AbsolutePath.EndsWith("/work")
            ? Json("""{"plan":[1,"x",null,[]],"questions":[5],"live":3,"checks":[7],"shots":["s"],"versions":[true],"requests":[[]]}""")
            : Json("""{"sessions":[1,"x",[],null],"events":[3,"y"],"tools":[9]}""")));
        var id = Guid.NewGuid();
        Assert.Empty((await client.SessionsAsync(Access, default)).Value!);
        Assert.Empty((await client.EventsAsync(Access, id, 0, default)).Value!);
        Assert.Empty((await client.ToolsAsync(Access, default)).Value!);
        var work = (await client.WorkAsync(Access, id, default)).Value!;
        Assert.Empty(work.Plan);
        Assert.Empty(work.Questions);
        Assert.Empty(work.Requests!);
    }

    [Theory]
    [InlineData("""{"error":"unknown_request","message":"m"}""")]
    [InlineData("""{"error":{"code":"unknown_request","message":"m"}}""")]
    public async Task A_refusal_is_read_in_the_flat_and_the_nested_shape(string body)
    {
        var (client, _) = Make((_, _) => Task.FromResult(Json(body, HttpStatusCode.NotFound)));
        var reply = await client.SettleRequestAsync(Access, Guid.NewGuid(), "r1", true, default);
        Assert.Equal((RunnerCodes.Refused, "unknown_request"), (reply.Code, reply.Detail));
    }

    [Theory]
    [InlineData("""{"id":"r1","state":"open"}""")]
    [InlineData("""{"id":"r1","state":"declined"}""")]
    [InlineData("""{"id":"other","state":"confirmed"}""")]
    [InlineData("""{"ok":true}""")]
    public async Task A_settle_counts_only_when_the_returned_request_is_in_the_state_asked_for(string body)
    {
        var (client, _) = Make((_, _) => Task.FromResult(Json(body)));
        Assert.Equal(RunnerCodes.BadAnswer, (await client.SettleRequestAsync(Access, Guid.NewGuid(), "r1", true, default)).Code);
    }
}
