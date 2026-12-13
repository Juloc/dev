using System.Net;
using System.Text;
using Dev.Integrations.Runner;
using Dev.Tools;

namespace Dev.Tests;

/// <summary>The tool calls of the runner client and their errors, against a made-up handler.</summary>
public class RunnerToolsClientTests
{
    private static readonly RunnerAccess Access = new("http://192.0.2.10:8780", "secret-key-value-not-real");

    private sealed class Handler(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body)> Seen { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Seen.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            return answer(request, body);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private const string Gh = """{"name":"gh","version":"2.1.0","previous":"2.0.0","newest":"2.2.0","lastCheck":"2026-12-13T03:30:00+00:00","lastError":null,"automatic":true,"updating":false}""";

    [Fact]
    public async Task The_tools_are_listed_and_the_three_changes_are_sent()
    {
        var handler = new Handler((r, _) => r.RequestUri!.AbsolutePath == "/v1/tools" ? Json($$"""{"tools":[{{Gh}},{"name":"../x"}]}""") : Json(Gh, r.RequestUri.AbsolutePath.EndsWith("update") ? HttpStatusCode.Accepted : HttpStatusCode.OK));
        var client = new RunnerClient(new Factory(handler));
        var tools = (await client.ToolsAsync(Access, default)).Value!;
        var gh = Assert.Single(tools);   // a name that is not kebab-case is dropped
        Assert.Equal(("gh", "2.1.0", "2.0.0", "2.2.0", true, false), (gh.Name, gh.Version, gh.Previous, gh.Newest, gh.Automatic, gh.Updating));
        Assert.NotNull(gh.LastCheck);
        Assert.True((await client.UpdateToolAsync(Access, "gh", default)).Ok);
        Assert.True((await client.RollbackToolAsync(Access, "gh", default)).Ok);
        Assert.True((await client.SetToolAutoAsync(Access, "gh", false, default)).Ok);
        Assert.Equal(["/v1/tools", "/v1/tools/gh/update", "/v1/tools/gh/rollback", "/v1/tools/gh/auto"], handler.Seen.Select(s => s.Path));
        Assert.Contains("\"on\":false", handler.Seen[^1].Body);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("gh/update")]
    [InlineData("GH")]
    [InlineData("")]
    public async Task A_bad_tool_name_never_reaches_the_runner(string name)
    {
        var handler = new Handler((_, _) => Json(Gh));
        var reply = await new RunnerClient(new Factory(handler)).UpdateToolAsync(Access, name, default);
        Assert.False(reply.Ok);
        Assert.Empty(handler.Seen);
        Assert.False(new ToolRef(name).Check().Error is null);
    }

    [Theory]
    [InlineData("update_running", HttpStatusCode.Conflict, "tool_busy")]
    [InlineData("no_previous", HttpStatusCode.Conflict, "tool_no_previous")]
    [InlineData("not_found", HttpStatusCode.NotFound, "runner_tool_gone")]
    public async Task The_runners_refusals_become_stable_errors(string code, HttpStatusCode status, string expected)
    {
        var handler = new Handler((_, _) => Json("{\"error\":{\"code\":\"" + code + "\",\"message\":\"m\"}}", status));
        var reply = await new RunnerClient(new Factory(handler)).RollbackToolAsync(Access, "gh", default);
        Assert.Equal(expected, ToolErrors.From(reply).Code);
    }
}
