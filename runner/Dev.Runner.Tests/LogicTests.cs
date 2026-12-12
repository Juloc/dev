using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dev.Runner;

namespace Dev.Runner.Tests;

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public class LogicTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("runner-logic-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    static string Hex(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

    [Fact]
    public void The_key_is_checked_by_its_hash()
    {
        Assert.True(KeyCheck.Matches("Bearer secret-1", Hex("secret-1")));
        Assert.False(KeyCheck.Matches("Bearer secret-2", Hex("secret-1")));
        Assert.False(KeyCheck.Matches("secret-1", Hex("secret-1")));
        Assert.False(KeyCheck.Matches(null, Hex("secret-1")));
        Assert.False(KeyCheck.Matches("Bearer x", "not-hex"));
    }

    [Theory]
    [InlineData("../etc", false)]
    [InlineData("a/b", false)]
    [InlineData("Upper", false)]
    [InlineData("a--b", false)]
    [InlineData("-a", false)]
    [InlineData("", false)]
    [InlineData("full-worth", true)]
    [InlineData("app2", true)]
    public void Names_are_kebab_case(string name, bool ok) => Assert.Equal(ok, Validation.IsKebab(name));

    [Fact]
    public void A_folder_must_exist_directly_under_the_root_and_may_not_be_a_link_out()
    {
        var projects = Path.Combine(_root, "projects");
        Directory.CreateDirectory(Path.Combine(projects, "good"));
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(Path.Combine(projects, "evil"), outside);
        Directory.CreateDirectory(Path.Combine(projects, "inner"));
        Directory.CreateSymbolicLink(Path.Combine(projects, "alias"), Path.Combine(projects, "inner"));

        Assert.Equal(Path.Combine(projects, "good"), Validation.Folder("good", projects, "invalid_project", "p"));
        Assert.Equal(Path.Combine(projects, "alias"), Validation.Folder("alias", projects, "invalid_project", "p"));
        foreach (var bad in new[] { "evil", "missing", "..", "good/x", "../outside" })
            Assert.Equal("invalid_project", Assert.Throws<ApiException>(() => Validation.Folder(bad, projects, "invalid_project", "p")).Code);
    }

    [Fact]
    public void Prompt_and_name_have_limits()
    {
        Assert.Null(Validation.Prompt(null));
        Assert.Equal("hi", Validation.Prompt("hi"));
        Assert.Equal("invalid_prompt", Assert.Throws<ApiException>(() => Validation.Prompt(new string('a', 8001))).Code);
        Assert.Equal("invalid_prompt", Assert.Throws<ApiException>(() => Validation.Prompt("a\0b")).Code);
        Assert.Equal(new string('a', 80), Validation.Name(new string('a', 80)));
        Assert.Equal("invalid_name", Assert.Throws<ApiException>(() => Validation.Name(new string('a', 81))).Code);
        Assert.Equal("invalid_name", Assert.Throws<ApiException>(() => Validation.Name("a\nb")).Code);
    }

    [Fact]
    public void State_comes_from_the_events()
    {
        Assert.Equal("starting", SessionState.Derive(false, true, []));
        Assert.Equal("running", SessionState.Derive(false, true, ["SessionStart", "UserPromptSubmit"]));
        Assert.Equal("running", SessionState.Derive(false, true, ["Stop", "PreToolUse"]));
        Assert.Equal("waiting", SessionState.Derive(false, true, ["PreToolUse", "Notification"]));
        Assert.Equal("waiting", SessionState.Derive(false, true, ["PostToolUse", "Stop"]));
        Assert.Equal("stopped", SessionState.Derive(false, true, ["Stop", "SessionEnd"]));
        Assert.Equal("stopped", SessionState.Derive(false, false, ["PreToolUse"]));
        Assert.Equal("stopped", SessionState.Derive(true, true, []));
    }

    [Fact]
    public void The_hook_line_is_short_and_has_no_transcript()
    {
        var now = DateTimeOffset.Parse("2026-12-12T10:00:00Z");
        var stop = JsonDocument.Parse(HookRecorder.BuildLine("""{"hook_event_name":"Stop","transcript_path":"/x"}""", now)).RootElement;
        Assert.Equal("Stop", stop.GetProperty("event").GetString());
        Assert.Equal("", stop.GetProperty("text").GetString()); // /x does not exist: no text, no error
        var noText = JsonDocument.Parse(HookRecorder.BuildLine("""{"hook_event_name":"Stop"}""", now)).RootElement;
        Assert.Equal("", noText.GetProperty("text").GetString());

        var long1 = new string('x', 500);
        var tool = HookRecorder.BuildLine("{\"hook_event_name\":\"PreToolUse\",\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"" + long1 + "\"}}", now);
        var t = JsonDocument.Parse(tool).RootElement;
        Assert.Equal("Bash", t.GetProperty("tool").GetString());
        Assert.Equal(200, t.GetProperty("text").GetString()!.Length);

        var bad = JsonDocument.Parse(HookRecorder.BuildLine("not json", now)).RootElement;
        Assert.Equal("Unreadable", bad.GetProperty("event").GetString());
    }

    [Fact]
    public void The_hook_command_appends_one_line_per_call_and_reads_them_back()
    {
        var id = Guid.NewGuid();
        string? Env(string n) => n == "RUNNER_STATE" ? _root : null;
        Assert.Equal(0, HookRecorder.Run([id.ToString()], new StringReader("""{"hook_event_name":"PreToolUse","tool_name":"Read"}"""), Env));
        Assert.Equal(0, HookRecorder.Run([id.ToString()], new StringReader("""{"hook_event_name":"Notification","message":"needs you"}"""), Env));
        Assert.Equal(0, HookRecorder.Run(["not-a-uuid"], new StringReader("{}"), Env));
        var all = HookRecorder.Read(_root, id, 0);
        Assert.Equal(["PreToolUse", "Notification"], all.Select(e => e.Event));
        Assert.Equal([1, 2], all.Select(e => e.N));
        Assert.Equal("Notification", Assert.Single(HookRecorder.Read(_root, id, 1)).Event);
    }

    [Fact]
    public void The_arguments_are_built_as_lists()
    {
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var eng = SessionService.EngineArgs(id, "my run", "/s/settings.json", "-rm -rf; $(x)");
        Assert.Equal(["--session-id", id.ToString(), "--name", "my run", "--remote-control", "--settings", "/s/settings.json", "--", "-rm -rf; $(x)"], eng);
        Assert.DoesNotContain("--", SessionService.EngineArgs(id, "n", "/s", null).Skip(7));

        var name = Tmux.SessionName(id);
        Assert.Equal("wb-11111111", name);
        var args = Tmux.NewSessionArgs(name, "/p/app", new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = "/a/one" }, "claude", eng);
        Assert.Equal(["new-session", "-d", "-s", "wb-11111111", "-c", "/p/app", "-e", "CLAUDE_CONFIG_DIR=/a/one", "--", "claude"], args.Take(10));
    }

    [Fact]
    public void The_settings_file_has_a_command_hook_for_every_event()
    {
        var id = Guid.NewGuid();
        var r = JsonDocument.Parse(SessionService.BuildSettings("'/bin/runner'", id)).RootElement.GetProperty("hooks");
        foreach (var ev in new[] { "SessionStart", "UserPromptSubmit", "PreToolUse", "PostToolUse", "Notification", "Stop", "SessionEnd" })
        {
            var h = r.GetProperty(ev)[0].GetProperty("hooks")[0];
            Assert.Equal("command", h.GetProperty("type").GetString());
            Assert.Equal($"'/bin/runner' hook {id}", h.GetProperty("command").GetString());
        }
    }

    [Fact]
    public void The_config_needs_a_real_hash()
    {
        var env = new Dictionary<string, string> { ["RUNNER_KEY_SHA256"] = Hex("k"), ["RUNNER_PROJECTS"] = "/p", ["RUNNER_STATE"] = "/s", ["RUNNER_ACCOUNTS"] = "/a" };
        var c = RunnerConfig.FromEnvironment(n => env.GetValueOrDefault(n));
        Assert.Equal("claude", c.EngineClaude);
        env["RUNNER_KEY_SHA256"] = "abc";
        Assert.Throws<InvalidOperationException>(() => RunnerConfig.FromEnvironment(n => env.GetValueOrDefault(n)));
    }

    [Fact]
    public void Stop_reads_the_last_assistant_text_from_the_transcript_and_survives_a_bad_one()
    {
        var dir = Directory.CreateTempSubdirectory("runner-tr-");
        try
        {
            var path = Path.Combine(dir.FullName, "s.jsonl");
            File.WriteAllLines(path, [
                """{"type":"user","message":{"content":"hi"}}""",
                """{"type":"assistant","message":{"content":[{"type":"text","text":"first"}]}}""",
                "not json",
                """{"type":"assistant","message":{"content":[{"type":"tool_use","name":"Bash"},{"type":"text","text":"All set."}]}}""",
                """{"type":"system","subtype":"x"}"""]);
            Assert.Equal("All set.", HookRecorder.LastAssistantText(path));
            Assert.Equal("", HookRecorder.LastAssistantText(Path.Combine(dir.FullName, "missing.jsonl")));
            Assert.Equal("", HookRecorder.LastAssistantText("relative.jsonl"));
            Assert.Equal("", HookRecorder.LastAssistantText(null));
            var line = JsonDocument.Parse(HookRecorder.BuildLine("{\"hook_event_name\":\"Stop\",\"transcript_path\":" + JsonSerializer.Serialize(path) + "}", DateTimeOffset.UtcNow)).RootElement;
            Assert.Equal("All set.", line.GetProperty("text").GetString());
        }
        finally { dir.Delete(true); }
    }
}
