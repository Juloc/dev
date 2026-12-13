using System.Net;
using System.Text;
using Base.Accounts;
using Dev.DockerApp;
using Dev.Integrations.DockerApp;
using Dev.Integrations.Runner;
using Dev.Store;
using Dev.Work;

namespace Dev.Tests;

/// <summary>The client of the docker app's install door against a made-up handler: the key only to the connection's address, no redirect, the cap, bad ids never sent, refusal codes typed, the link and the address guard.</summary>
public class DockerAppClientTests
{
    private const string Key = "secret-key-value-not-real";
    private static readonly DockerAppAccess Access = new("https://docker.example.com", Key);

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen { get; } = [];
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add(request);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            return await answer(request);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(8) };
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static (DockerAppClient Client, Handler Handler) Make(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer)
    {
        var handler = new Handler(answer);
        return (new DockerAppClient(new Factory(handler)), handler);
    }

    [Fact]
    public async Task The_key_goes_only_to_the_connections_address_in_the_header()
    {
        var (client, handler) = Make(_ => Task.FromResult(Json("""{"apps":[{"id":"todo","label":"Todo","version":"1.0.0","installed":false,"blocked":null},{"id":"Bad Id","label":"x"}]}""")));
        var reply = await client.AppsAsync(Access, default);
        Assert.True(reply.Ok);
        var app = Assert.Single(reply.Value!);
        Assert.Equal("todo", app.Id);
        var request = Assert.Single(handler.Seen);
        Assert.Equal("https://docker.example.com/api/install/v1/apps", request.RequestUri!.ToString());
        Assert.Equal("Bearer " + Key, request.Headers.Authorization!.ToString());
        Assert.DoesNotContain(Key, request.RequestUri.ToString());
        Assert.DoesNotContain(Key, Assert.Single(handler.Bodies));
        Assert.DoesNotContain(Key, Access.ToString());
    }

    [Fact]
    public async Task A_redirect_is_not_followed_and_is_a_refusal()
    {
        var calls = 0;
        var (client, handler) = Make(_ =>
        {
            calls++;
            var r = new HttpResponseMessage(HttpStatusCode.Found);
            r.Headers.Location = new Uri("https://evil.example.org/steal");
            return Task.FromResult(r);
        });
        var reply = await client.AppsAsync(Access, default);
        Assert.False(reply.Ok);
        Assert.Equal(DockerAppCodes.Refused, reply.Code);
        Assert.Equal(1, calls);
        Assert.All(handler.Seen, r => Assert.Equal("docker.example.com", r.RequestUri!.Host));
    }

    [Fact]
    public async Task The_handler_of_the_client_does_not_follow_redirects_or_use_a_proxy()
    {
        using var handler = RunnerGuard.CreateHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.False(handler.UseCookies);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_body_over_the_cap_is_refused()
    {
        var big = "{\"apps\":[],\"pad\":\"" + new string('a', DockerAppClient.MaxAnswerBytes + 10) + "\"}";
        var (client, _) = Make(_ => Task.FromResult(Json(big)));
        var reply = await client.AppsAsync(Access, default);
        Assert.Equal(DockerAppCodes.TooLarge, reply.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Todo")]
    [InlineData("a b")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("todo?x=1")]
    public async Task A_bad_app_id_is_never_sent(string app)
    {
        var (client, handler) = Make(_ => Task.FromResult(Json("""{"id":"j1"}""")));
        Assert.Equal(DockerAppCodes.BadInput, (await client.StartInstallAsync(Access, app, null, false, default)).Code);
        Assert.Equal(DockerAppCodes.BadInput, (await client.StartUninstallAsync(Access, app, default)).Code);
        Assert.Empty(handler.Seen);
    }

    [Fact]
    public async Task A_too_long_app_id_and_a_bad_host_are_never_sent()
    {
        var (client, handler) = Make(_ => Task.FromResult(Json("""{"id":"j1"}""")));
        Assert.Equal(DockerAppCodes.BadInput, (await client.StartInstallAsync(Access, new string('a', 41), null, false, default)).Code);
        Assert.Equal(DockerAppCodes.BadInput, (await client.StartInstallAsync(Access, "todo", "bad host/x", false, default)).Code);
        Assert.Empty(handler.Seen);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a b")]
    [InlineData("../installs")]
    [InlineData("a/b")]
    [InlineData("a?b=1")]
    public async Task A_bad_job_id_is_never_sent(string id)
    {
        var (client, handler) = Make(_ => Task.FromResult(Json("{}")));
        Assert.Equal(DockerAppCodes.BadInput, (await client.JobAsync(Access, id, default)).Code);
        Assert.Empty(handler.Seen);
    }

    [Fact]
    public async Task An_install_posts_the_app_and_replace_and_an_uninstall_the_app()
    {
        var (client, handler) = Make(_ => Task.FromResult(Json("""{"id":"job-1"}""", HttpStatusCode.Accepted)));
        Assert.Equal("job-1", (await client.StartInstallAsync(Access, "todo", "todo.example.com", true, default)).Value);
        Assert.Equal("job-1", (await client.StartUninstallAsync(Access, "todo", default)).Value);
        Assert.Equal("/api/install/v1/installs", handler.Seen[0].RequestUri!.AbsolutePath);
        Assert.Equal("""{"app":"todo","replace":true,"host":"todo.example.com"}""", handler.Bodies[0]);
        Assert.Equal("/api/install/v1/uninstalls", handler.Seen[1].RequestUri!.AbsolutePath);
        Assert.Equal("""{"app":"todo"}""", handler.Bodies[1]);
    }

    [Theory]
    [InlineData(409, "exists", DockerAppCodes.Exists)]
    [InlineData(404, "not_found", DockerAppCodes.NotFound)]
    [InlineData(409, "not_installed", DockerAppCodes.NotInstalled)]
    [InlineData(409, "protected", DockerAppCodes.Protected)]
    [InlineData(409, "system_app", DockerAppCodes.SystemApp)]
    [InlineData(409, "install_busy", DockerAppCodes.Refused)]
    [InlineData(400, "invalid", DockerAppCodes.Refused)]
    [InlineData(401, "unauthorized", DockerAppCodes.Denied)]
    [InlineData(403, "forbidden", DockerAppCodes.Denied)]
    [InlineData(503, "x", DockerAppCodes.Offline)]
    public async Task Refusal_codes_become_typed_errors_and_the_code_is_kept_for_the_log(int status, string code, string expected)
    {
        var (client, _) = Make(_ => Task.FromResult(Json("{\"error\":{\"code\":\"" + code + "\",\"message\":\"secret text\"}}", (HttpStatusCode)status)));
        var reply = await client.StartInstallAsync(Access, "todo", null, false, default);
        Assert.Equal(expected, reply.Code);
        Assert.Equal(code, reply.Detail);
        Assert.DoesNotContain("secret text", DockerAppErrors.From(reply).Message);
    }

    [Fact]
    public async Task A_job_is_read_with_steps_and_a_question_on_the_docker_apps_origin()
    {
        var (client, _) = Make(_ => Task.FromResult(Json("""
            {"id":"job-1","kind":"install","app":"todo","steps":[{"key":"catalog","state":"done","detail":null},{"key":"start","state":"running"}],"outcome":null,"address":null,
             "question":{"key":"exceptions"},"answerHref":"/installs/job-1/answer"}
            """)));
        var job = (await client.JobAsync(Access, "job-1", default)).Value!;
        Assert.Equal(2, job.Steps.Count);
        Assert.Equal("https://docker.example.com/installs/job-1/answer", job.Question!.AnswerHref);
    }

    [Theory]
    [InlineData("https://evil.example.org/installs/j/answer")]
    [InlineData("http://docker.example.com/installs/j/answer")]
    [InlineData("https://docker.example.com.evil.example.org/x")]
    [InlineData("https://user@docker.example.com/x")]
    [InlineData("//evil.example.org/x")]
    [InlineData("javascript:alert(1)")]
    [InlineData("installs/j/answer")]
    public async Task An_answer_address_on_another_origin_is_refused(string href)
    {
        var (client, _) = Make(_ => Task.FromResult(Json("{\"id\":\"j\",\"kind\":\"install\",\"app\":\"todo\",\"steps\":[],\"question\":{\"key\":\"address\",\"answerHref\":\"" + href + "\"}}")));
        Assert.Equal(DockerAppCodes.BadAnswer, (await client.JobAsync(Access, "j", default)).Code);
    }

    [Fact]
    public void An_absolute_answer_address_on_the_same_origin_passes()
    {
        Assert.Equal("https://docker.example.com/installs/j/answer", DockerAppClient.SameOrigin("https://docker.example.com", "https://docker.example.com/installs/j/answer"));
    }

    [Theory]
    [InlineData("https://docker.example.com", "https://docker.example.com")]
    [InlineData("https://docker.example.com:8443/", "https://docker.example.com:8443")]
    [InlineData("http://localhost:8080", "http://localhost:8080")]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080")]
    public void A_good_address_is_kept(string input, string expected) => Assert.Equal(expected, DockerAppSettingRules.NormalizeUrl(input));

    [Theory]
    [InlineData("http://docker.example.com")]                 // plain http only on this machine
    [InlineData("http://192.0.2.10:8080")]
    [InlineData("https://169.254.169.254")]                   // cloud metadata
    [InlineData("https://[fe80::1]")]
    [InlineData("https://[::ffff:169.254.169.254]")]
    [InlineData("https://0.0.0.0")]
    [InlineData("https://user@docker.example.com")]
    [InlineData("https://docker.example.com/path")]
    [InlineData("https://docker.example.com/?a=1")]
    [InlineData("ftp://docker.example.com")]
    [InlineData("docker.example.com")]
    public void A_wrong_address_is_refused(string input) => Assert.Null(DockerAppSettingRules.NormalizeUrl(input));

    [Theory]
    [InlineData("169.254.169.254")]
    [InlineData("169.254.0.1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("0.0.0.0")]
    [InlineData("fd00:ec2::254")]
    public void The_connection_guard_refuses_link_local_and_metadata_addresses(string ip) => Assert.False(RunnerGuard.Allowed(IPAddress.Parse(ip)));

    [Fact]
    public void A_missing_connection_or_a_link_without_the_scope_is_not_connected()
    {
        Assert.Equal(DockerAppCodes.NotConnected, DockerAppLink.Resolve("https://docker.example.com", null).Error!.Code);
        Assert.Equal(DockerAppCodes.NotConnected, DockerAppLink.Resolve("https://docker.example.com", new AppConnection("https://docker.example.com", "https://docker.example.com", Key, ["read"])).Error!.Code);
        Assert.Equal(DockerAppCodes.NotConnected, DockerAppLink.Resolve(null, new AppConnection("https://docker.example.com", "https://docker.example.com", Key, ["install"])).Error!.Code);
        Assert.Equal(DockerAppCodes.NotConnected, DockerAppLink.Resolve("https://docker.example.com", new AppConnection("https://docker.example.com", "https://169.254.169.254", Key, ["install"])).Error!.Code);
    }

    [Fact]
    public void A_link_with_the_scope_install_gives_its_own_address_and_key()
    {
        var access = DockerAppLink.Resolve("https://docker.example.com", new AppConnection("https://docker.example.com", "https://docker.example.com", Key, ["install"])).Value;
        Assert.Equal("https://docker.example.com", access.BaseUrl);
        Assert.Equal(Key, access.Key);
    }

    [Fact]
    public void The_store_services_are_for_the_store_permission_and_never_a_tool()
    {
        foreach (var info in new[] { new ListStoreApps(null!, null!).Info, new InstallApp(null!).Info, new UpdateApp(null!).Info, new UninstallApp(null!, null!).Info, new GetInstallJob(null!, null!).Info, new SettleInstallRequest(null!, null!, null!).Info })
            Assert.Equal("dev.store", info.Permission);
        foreach (var t in new[] { typeof(ListStoreApps), typeof(InstallApp), typeof(UpdateApp), typeof(UninstallApp), typeof(GetInstallJob), typeof(SettleInstallRequest) })
            Assert.NotNull(Attribute.GetCustomAttribute(t, typeof(Base.Service.NoToolAttribute)));
    }

    [Theory]
    [InlineData("""{"error":"system_app","message":"m"}""", DockerAppCodes.SystemApp)]
    [InlineData("""{"error":{"code":"system_app"}}""", DockerAppCodes.SystemApp)]
    [InlineData("""{"error":"exists"}""", DockerAppCodes.Exists)]
    [InlineData("""{"error":"no_version"}""", DockerAppCodes.NoVersion)]
    [InlineData("""{"error":"invalid"}""", DockerAppCodes.Invalid)]
    [InlineData("""{"error":"invalid_link"}""", DockerAppCodes.InvalidLink)]
    [InlineData("""{"error":"no_backup_dir"}""", DockerAppCodes.NoBackupDir)]
    [InlineData("""{"error":"install_busy"}""", DockerAppCodes.InstallBusy)]
    [InlineData("""{"error":"db_not_configured"}""", DockerAppCodes.DbNotConfigured)]
    [InlineData("""{"error":{"code":"catalog_unavailable"}}""", DockerAppCodes.CatalogUnavailable)]
    [InlineData("""{"error":"something_new"}""", DockerAppCodes.Refused)]
    [InlineData("""[1]""", DockerAppCodes.Refused)]
    public async Task Base_flat_refusal_shape_and_the_nested_one_map_to_their_own_code(string body, string code)
    {
        var (client, _) = Make(_ => Task.FromResult(Json(body, HttpStatusCode.Conflict)));
        var reply = await client.StartInstallAsync(Access, "todo", null, false, default);
        Assert.Equal(code, reply.Code);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[1,2]")]
    [InlineData("\"x\"")]
    [InlineData("7")]
    [InlineData("")]
    public async Task A_body_that_is_not_a_json_object_is_a_bad_answer_and_nothing_is_thrown(string body)
    {
        var (client, _) = Make(_ => Task.FromResult(Json(body)));
        Assert.Equal(DockerAppCodes.BadAnswer, (await client.AppsAsync(Access, default)).Code);
        Assert.Equal(DockerAppCodes.BadAnswer, (await client.StartInstallAsync(Access, "todo", null, false, default)).Code);
        Assert.Equal(DockerAppCodes.BadAnswer, (await client.JobAsync(Access, "j1", default)).Code);
    }

    [Fact]
    public async Task Entries_that_are_not_objects_are_skipped_and_the_system_flag_is_kept()
    {
        var (client, _) = Make(_ => Task.FromResult(Json("""{"apps":[1,"x",[],{"id":"julos","label":"JulOS","version":"1","installed":true,"system":true},{"id":"todo","system":"yes"}]}""")));
        var apps = (await client.AppsAsync(Access, default)).Value!;
        Assert.Equal(["julos", "todo"], apps.Select(a => a.Id));
        Assert.True(apps[0].System);
        Assert.False(apps[1].System);
    }

    [Theory]
    [InlineData("https://todo.example.com", "https://todo.example.com")]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080")]
    [InlineData("http://localhost:8080", "http://localhost:8080")]
    [InlineData("http://todo.example.com", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("https://user:pw@todo.example.com", null)]
    [InlineData("https://todo.example.com/path", null)]
    [InlineData("todo.example.com", null)]
    [InlineData("//todo.example.com", null)]
    [InlineData("", null)]
    public void A_job_address_is_kept_only_as_an_https_origin_or_loopback_http(string address, string? expected) => Assert.Equal(expected, DockerAppClient.AddressOf(address));

    [Fact]
    public async Task A_bad_job_address_is_dropped_and_a_good_one_kept()
    {
        var json = (string address) => """{"id":"j1","kind":"install","app":"todo","steps":[],"outcome":"ok","address":"__A__"}""".Replace("__A__", address);
        var (bad, _) = Make(_ => Task.FromResult(Json(json("javascript:alert(1)"))));
        var job = (await bad.JobAsync(Access, "j1", default)).Value!;
        Assert.Null(job.Address);
        Assert.Equal("ok", job.Outcome);
        var (good, _) = Make(_ => Task.FromResult(Json(json("https://todo.example.com"))));
        Assert.Equal("https://todo.example.com", (await good.JobAsync(Access, "j1", default)).Value!.Address);
    }
}
