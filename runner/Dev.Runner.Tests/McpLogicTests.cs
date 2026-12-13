using System.Text.Json;
using Dev.Runner;

namespace Dev.Runner.Tests;

/// <summary>The checks of the tool inputs and the waiting of ask, without a server.</summary>
public sealed class McpLogicTests
{
    static string Code(Action a) => Assert.Throws<ApiException>(a).Code;

    [Fact]
    public void Plan_limits()
    {
        Assert.Single(Validation.Plan([new("a", "A")]));
        Assert.Equal("invalid_input", Code(() => Validation.Plan([])));
        Assert.Equal("invalid_input", Code(() => Validation.Plan(null)));
        Assert.Equal("invalid_input", Code(() => Validation.Plan(Enumerable.Range(0, 31).Select(i => new PlanStepInput("s" + i, "t")).ToList())));
        Assert.Equal(30, Validation.Plan(Enumerable.Range(0, 30).Select(i => new PlanStepInput("s" + i, "t")).ToList()).Count);
        Assert.Equal("invalid_input", Code(() => Validation.Plan([new("a", "A"), new("a", "B")])));
        Assert.Equal("invalid_input", Code(() => Validation.Plan([new("Bad Id", "A")])));
        Assert.Equal("invalid_input", Code(() => Validation.Plan([new("a", new string('x', 121))])));
        Assert.Equal("invalid_input", Code(() => Validation.Plan([new("a", "x\u0007y")])));
        Assert.Equal("invalid_input", Code(() => Validation.Plan([new("a", "")])));
    }

    [Fact]
    public void Step_states_notes_and_progress()
    {
        foreach (var s in new[] { "waiting", "running", "check", "done", "red" }) Assert.Equal(s, Validation.StepState(s));
        Assert.Equal("invalid_input", Code(() => Validation.StepState("flying")));
        Assert.Equal("invalid_input", Code(() => Validation.StepState(null)));
        Assert.Equal("", Validation.Note(null));
        Assert.Equal("invalid_input", Code(() => Validation.Note(new string('n', 301))));
        Assert.Equal(200, Validation.Progress(new string('x', 500)).Length);
        Assert.Equal("a b", Validation.Progress("a\nb"));
        Assert.Equal("invalid_input", Code(() => Validation.Progress("  ")));
    }

    [Fact]
    public void Question_limits()
    {
        Assert.Single(Validation.Questions([new("q", "Why?", ["a", "b"], "a")], "plain"));
        Assert.Equal("invalid_input", Code(() => Validation.Questions([], "plain")));
        Assert.Equal("invalid_input", Code(() => Validation.Questions(Enumerable.Range(0, 11).Select(i => new QuestionInput("q" + i, "t", null, null)).ToList(), "plain")));
        Assert.Equal("invalid_input", Code(() => Validation.Questions([new("q", new string('x', 501), null, null)], "plain")));
        Assert.Equal("invalid_input", Code(() => Validation.Questions([new("q", "t", Enumerable.Range(0, 9).Select(i => "c" + i).ToList(), null)], "plain")));
        Assert.Equal("invalid_input", Code(() => Validation.Questions([new("q", "t", [new string('c', 121)], null)], "plain")));
        Assert.Equal("invalid_input", Code(() => Validation.Questions([new("q", "t", ["a"], "zzz")], "plain")));
        Assert.Equal("invalid_input", Code(() => Validation.Questions([new("q", "t", null, null), new("q", "u", null, null)], "plain")));
        Assert.Equal("invalid_input", Code(() => Validation.Mode("wild")));
        Assert.Equal("plain", Validation.Mode(null));
    }

    [Fact]
    public void Answer_limits()
    {
        var q = new Question("q", "t", ["a", "b"], null, "plain");
        Assert.Equal("a", Validation.Answer(q, "a", null));
        Assert.Equal("hello", Validation.Answer(q, null, " hello "));
        Assert.Equal("invalid_answer", Code(() => Validation.Answer(q, "c", null)));
        Assert.Equal("invalid_answer", Code(() => Validation.Answer(q, null, "")));
        Assert.Equal("invalid_answer", Code(() => Validation.Answer(q, null, new string('x', 2001))));
        Assert.Equal("invalid_answer", Code(() => Validation.Answer(q, null, "a\0b")));
    }

    static SessionWork Work(TimeSpan wait, out string dir)
    {
        dir = Directory.CreateTempSubdirectory("work-").FullName;
        return new SessionWork(Guid.NewGuid(), dir, wait, TimeProvider.System);
    }

    [Fact]
    public async Task Ask_returns_the_answers_of_all_questions()
    {
        var work = Work(TimeSpan.FromSeconds(10), out var dir);
        try
        {
            var ask = work.Ask(Validation.Questions([new("a", "A?", null, null), new("b", "B?", ["x", "y"], "x")], "plain"), default);
            Assert.Equal(2, work.View().Questions.Count);
            work.Answer("a", null, "free");
            Assert.False(ask.IsCompleted);
            work.Answer("b", "y", null);
            var r = await ask;
            Assert.False(r.TimedOut);
            Assert.Equal(["a=free", "b=y"], r.Answers.Select(x => x.Id + "=" + x.Answer));
            Assert.Empty(work.View().Questions);
            Assert.Equal("unknown_question", Assert.Throws<ApiException>(() => work.Answer("a", null, "late")).Code);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Ask_times_out_cleanly_and_a_late_answer_is_refused()
    {
        var work = Work(TimeSpan.FromMilliseconds(150), out var dir);
        try
        {
            var r = await work.Ask(Validation.Questions([new("a", "A?", null, null)], "plain"), default);
            Assert.True(r.TimedOut);
            Assert.Empty(r.Answers);
            Assert.Empty(work.View().Questions);
            Assert.Equal("unknown_question", Assert.Throws<ApiException>(() => work.Answer("a", null, "late")).Code);
            // the same id can be asked again afterwards
            var again = work.Ask(Validation.Questions([new("a", "A?", null, null)], "plain"), default);
            work.Answer("a", null, "now");
            Assert.False((await again).TimedOut);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Ask_ends_when_the_caller_goes_away_and_open_questions_are_capped()
    {
        var work = Work(TimeSpan.FromSeconds(30), out var dir);
        try
        {
            using var cts = new CancellationTokenSource();
            var ask = work.Ask(Validation.Questions([new("a", "A?", null, null)], "plain"), cts.Token);
            cts.Cancel();
            Assert.True((await ask).TimedOut);
            Assert.Empty(work.View().Questions);
            _ = work.Ask(Validation.Questions(Enumerable.Range(0, 10).Select(i => new QuestionInput("p" + i, "t", null, null)).ToList(), "plain"), default);
            _ = work.Ask(Validation.Questions(Enumerable.Range(0, 10).Select(i => new QuestionInput("r" + i, "t", null, null)).ToList(), "plain"), default);
            Assert.Equal("too_many_questions", (await Assert.ThrowsAsync<ApiException>(() => work.Ask(Validation.Questions([new("z", "t", null, null)], "plain"), default))).Code);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task A_tool_error_is_a_result_and_a_bad_tool_is_a_json_rpc_error()
    {
        var work = Work(TimeSpan.FromSeconds(1), out var dir);
        try
        {
            var r = JsonDocument.Parse((await Mcp.Handle("""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"plan_set","arguments":{"steps":[]}}}""", work, default))!).RootElement;
            Assert.True(r.GetProperty("result").GetProperty("isError").GetBoolean());
            var e = JsonDocument.Parse((await Mcp.Handle("""{"jsonrpc":"2.0","id":"x","method":"tools/call","params":{"name":"nope"}}""", work, default))!).RootElement;
            Assert.Equal(-32602, e.GetProperty("error").GetProperty("code").GetInt32());
            var batch = JsonDocument.Parse((await Mcp.Handle("[]", work, default))!).RootElement;
            Assert.Equal(-32600, batch.GetProperty("error").GetProperty("code").GetInt32());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Install_requests_are_validated_limited_and_not_doubled()
    {
        var work = Work(TimeSpan.FromSeconds(1), out var dir);
        try
        {
            foreach (var bad in new[] { null, "", "Bad", "a b", "a/../b", "x_y", new string('a', 41), "a;rm" })
                Assert.Equal("invalid_input", Code(() => work.Request("install", bad)));
            var r = work.Request("install", "my-app");
            Assert.Equal(("install", "my-app", "open"), (r.Kind, r.App, r.State));
            Assert.Equal("request_open", Code(() => work.Request("install", "my-app")));
            work.Request("update", "my-app");   // another kind is fine
            for (var i = 0; i < 3; i++) work.Request("install", "app-" + i);
            Assert.Equal(5, work.View().Requests.Count(x => x.State == "open"));
            Assert.Equal("too_many_requests", Code(() => work.Request("install", "one-more")));
            work.Settle(r.Id, "declined");
            work.Request("install", "one-more");   // a settled one frees a place
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Only_an_open_request_can_be_settled_and_the_view_keeps_the_last_20()
    {
        var work = Work(TimeSpan.FromSeconds(1), out var dir);
        try
        {
            var r = work.Request("update", "my-app");
            Assert.Equal("invalid_input", Code(() => work.Settle(r.Id, "open")));
            Assert.Equal("invalid_input", Code(() => work.Settle(r.Id, null)));
            Assert.Equal("unknown_request", Code(() => work.Settle("nope", "confirmed")));
            Assert.Equal("unknown_request", Code(() => work.Settle(null, "confirmed")));
            Assert.Equal("confirmed", work.Settle(r.Id, "confirmed").State);
            Assert.Equal("unknown_request", Code(() => work.Settle(r.Id, "declined")));
            Assert.Equal("confirmed", work.View().Requests.Single().State);
            for (var i = 0; i < 25; i++) work.Settle(work.Request("install", "a" + i).Id, "declined");
            Assert.Equal(20, work.View().Requests.Count);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task The_tools_only_record_and_do_not_wait()
    {
        var work = Work(TimeSpan.FromSeconds(1), out var dir);
        try
        {
            var r = JsonDocument.Parse((await Mcp.Handle("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"install_request","arguments":{"app":"my-app"}}}""", work, default))!).RootElement.GetProperty("result");
            Assert.False(r.GetProperty("isError").GetBoolean());
            Assert.Contains("nothing happens until he confirms", r.GetProperty("content")[0].GetProperty("text").GetString());
            var u = JsonDocument.Parse((await Mcp.Handle("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"update_request","arguments":{"app":"../x"}}}""", work, default))!).RootElement.GetProperty("result");
            Assert.True(u.GetProperty("isError").GetBoolean());
            Assert.Equal("install", work.View().Requests.Single().Kind);
            var list = (await Mcp.Handle("""{"jsonrpc":"2.0","id":3,"method":"tools/list"}""", work, default))!;
            Assert.Contains("install_request", list);
            Assert.Contains("update_request", list);
        }
        finally { Directory.Delete(dir, true); }
    }
}
