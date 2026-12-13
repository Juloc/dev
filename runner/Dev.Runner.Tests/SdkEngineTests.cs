using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dev.Runner;

namespace Dev.Runner.Tests;

/// <summary>The SDK engine on the runner side: key file rules, no key in arguments, job file or events, job validation. A fake tmux script records its arguments; nothing real starts and no real key exists.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class SdkEngineTests : IDisposable
{
    const string FakeKey = "sk-ant-fake-key-for-tests-0001";
    readonly string _root = Directory.CreateTempSubdirectory("runner-sdk-").FullName;
    string P(params string[] parts) => Path.Combine([_root, .. parts]);
    public void Dispose() => Directory.Delete(_root, true);

    int _n;
    string KeyFile(UnixFileMode mode, string content = FakeKey + "\n")
    {
        var f = P(_n++ == 0 ? "key" : "key" + _n);
        File.WriteAllText(f, content);
        File.SetUnixFileMode(f, mode);
        return f;
    }

    (SessionService Svc, RunnerConfig Cfg, string TmuxLog) Make(string? keyFile, decimal budget = 5m)
    {
        Directory.CreateDirectory(P("projects", "demo-app"));
        Directory.CreateDirectory(P("accounts", "one"));
        Directory.CreateDirectory(P("sdk"));
        File.WriteAllText(P("sdk", "werkstatt-sdk.mjs"), "// stand-in");
        var log = P("tmux.log");
        var fake = P("fake-tmux.sh");
        File.WriteAllText(fake, $"#!/bin/sh\nprintf '%s\\n' \"$@\" >> '{log}'\nexit 0\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var cfg = new RunnerConfig(Convert.ToHexString(SHA256.HashData("k"u8.ToArray())).ToLowerInvariant(), P("projects"), P("state"), P("accounts"), "127.0.0.1:0", "claude",
            AnthropicKeyFile: keyFile, SdkBudgetUsd: budget, SdkDirectory: P("sdk"), NodeBinary: "/usr/bin/node", TmuxBinary: fake);
        return (new SessionService(cfg, new Tmux(cfg), "'/bin/true'", TimeProvider.System), cfg, log);
    }

    [Fact]
    public void Without_a_usable_key_file_the_account_is_not_offered_and_a_start_is_refused()
    {
        foreach (var keyFile in new string?[] { null, P("nothing-here"), KeyFile(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead),
                     KeyFile(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead), KeyFile(UnixFileMode.UserRead), KeyFile(UnixFileMode.UserRead | UnixFileMode.UserWrite, "") })
        {
            var (svc, _, log) = Make(keyFile);
            Assert.Equal(["one"], svc.Accounts());
            var e = Assert.Throws<ApiException>(() => svc.Start(new StartRequest("demo-app", SessionService.SdkAccount, "go", null)));
            Assert.Equal("invalid_account", e.Code);
            Assert.False(File.Exists(log));
        }
    }

    [Fact]
    public void With_a_key_file_of_mode_600_the_account_is_offered_after_the_folders()
    {
        var (svc, _, _) = Make(KeyFile(UnixFileMode.UserRead | UnixFileMode.UserWrite));
        Assert.Equal(["one", "api-guthaben"], svc.Accounts());
    }

    [Fact]
    public void A_folder_named_like_the_sdk_account_is_not_listed_twice()
    {
        var (svc, _, _) = Make(null);
        Directory.CreateDirectory(P("accounts", "api-guthaben"));
        Assert.Equal(["one"], svc.Accounts());
    }

    [Fact]
    public void The_key_never_reaches_tmux_arguments_the_job_file_or_the_events()
    {
        var (svc, _, log) = Make(KeyFile(UnixFileMode.UserRead | UnixFileMode.UserWrite), budget: 2.5m);
        var info = svc.Start(new StartRequest("demo-app", SessionService.SdkAccount, "build it", "sdk one", "claude-opus-4-8"));
        var args = File.ReadAllLines(log);
        Assert.Contains("/usr/bin/node", args);
        Assert.Contains(P("sdk", "werkstatt-sdk.mjs"), args);
        var jobPath = P("state", "sdk", info.Id.ToString("D") + ".json");
        Assert.Contains(jobPath, args);
        Assert.DoesNotContain("claude", args.Where(a => a == "claude"));   // not the claude binary
        Assert.True(args.All(a => !a.Contains(FakeKey) && !a.Contains("ANTHROPIC_API_KEY")), "the key or its variable is on the tmux command line");
        var job = File.ReadAllText(jobPath);
        Assert.DoesNotContain(FakeKey, job);
        var doc = JsonDocument.Parse(job).RootElement;
        Assert.Equal("build it", doc.GetProperty("prompt").GetString());
        Assert.Equal("claude-opus-4-8", doc.GetProperty("model").GetString());
        Assert.Equal(2.5m, doc.GetProperty("budgetUsd").GetDecimal());
        Assert.Equal(P("projects", "demo-app"), doc.GetProperty("cwd").GetString());
        Assert.Equal(P("key"), doc.GetProperty("keyFile").GetString());
        Assert.EndsWith("/hook/" + info.Id.ToString("D"), doc.GetProperty("hookUrl").GetString());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(jobPath));
        // the same MCP config and token as a claude session
        Assert.True(File.Exists(svc.Tokens.ConfigPath(info.Id)));
        Assert.Equal(svc.Tokens.ConfigPath(info.Id), doc.GetProperty("mcpConfig").GetString());
        // events: even a hook line built from text that holds the key is made by the script, which cuts it; the runner adds nothing of its own
        foreach (var f in Directory.EnumerateFiles(P("state"), "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".json") || f.Contains("/sessions/")))
            Assert.DoesNotContain(FakeKey, File.ReadAllText(f));
        svc.Stop(info.Id);
        Assert.False(File.Exists(jobPath));
    }

    [Fact]
    public void A_start_without_a_prompt_or_with_a_bad_model_is_refused()
    {
        var (svc, _, log) = Make(KeyFile(UnixFileMode.UserRead | UnixFileMode.UserWrite));
        Assert.Equal("invalid_prompt", Assert.Throws<ApiException>(() => svc.Start(new StartRequest("demo-app", SessionService.SdkAccount, null, null))).Code);
        Assert.Equal("invalid_model", Assert.Throws<ApiException>(() => svc.Start(new StartRequest("demo-app", SessionService.SdkAccount, "x", null, "gpt-5; rm -rf /"))).Code);
        Assert.Equal("invalid_project", Assert.Throws<ApiException>(() => svc.Start(new StartRequest("../etc", SessionService.SdkAccount, "x", null))).Code);
        Assert.False(File.Exists(log));
    }

    [Fact]
    public void The_default_model_is_sonnet()
    {
        var (svc, _, _) = Make(KeyFile(UnixFileMode.UserRead | UnixFileMode.UserWrite));
        var info = svc.Start(new StartRequest("demo-app", SessionService.SdkAccount, "x", null));
        Assert.Equal("claude-sonnet-5-5", JsonDocument.Parse(File.ReadAllText(P("state", "sdk", info.Id.ToString("D") + ".json"))).RootElement.GetProperty("model").GetString());
    }

    [Theory]
    [InlineData("0", false)]
    [InlineData("-1", false)]
    [InlineData("1001", false)]
    [InlineData("abc", false)]
    [InlineData("0.5", true)]
    [InlineData("1000", true)]
    public void The_budget_must_be_above_0_and_at_most_1000(string value, bool ok)
    {
        Func<string, string?> env = n => n switch
        {
            "RUNNER_KEY_SHA256" => new string('a', 64), "RUNNER_PROJECTS" => "/p", "RUNNER_STATE" => "/s", "RUNNER_ACCOUNTS" => "/a", "RUNNER_SDK_BUDGET_USD" => value, _ => null,
        };
        if (ok) Assert.Equal(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture), RunnerConfig.FromEnvironment(env).SdkBudgetUsd);
        else Assert.Throws<InvalidOperationException>(() => RunnerConfig.FromEnvironment(env));
    }

    [Fact]
    public void The_budget_defaults_to_5_and_no_key_file_by_default()
    {
        var cfg = RunnerConfig.FromEnvironment(n => n switch { "RUNNER_KEY_SHA256" => new string('a', 64), "RUNNER_PROJECTS" => "/p", "RUNNER_STATE" => "/s", "RUNNER_ACCOUNTS" => "/a", _ => null });
        Assert.Equal(5m, cfg.SdkBudgetUsd);
        Assert.Null(cfg.AnthropicKeyFile);
    }

    [Theory]
    [InlineData("claude-sonnet-5-5", true)]
    [InlineData("claude-opus-4-8", true)]
    [InlineData("gpt-5", false)]
    [InlineData("claude-", false)]
    [InlineData("claude-x y", false)]
    [InlineData("claude-x\n--flag", false)]
    [InlineData("Claude-Sonnet", false)]
    public void Model_names_are_checked(string model, bool ok)
    {
        if (ok) Assert.Equal(model, Validation.Model(model));
        else Assert.Equal("invalid_model", Assert.Throws<ApiException>(() => Validation.Model(model)).Code);
    }

    [Fact]
    public void The_job_checks_budget_paths_and_hook_address()
    {
        string Build(decimal budget = 1m, string cwd = "/r/demo", string hook = "http://127.0.0.1:8780/hook/x", string prompt = "go") =>
            SdkJob.Build(prompt, cwd, "/r", "claude-sonnet-5-5", "/s/mcp.json", null, budget, hook, "/k");
        Assert.Contains("\"budgetUsd\": 1", Build());
        foreach (var bad in new Action[] { () => Build(budget: 0), () => Build(budget: 1001m), () => Build(cwd: "/elsewhere/demo"), () => Build(cwd: "/rx/demo"), () => Build(cwd: "/r/../etc"),
                     () => Build(hook: "http://example.com/hook/x"), () => Build(hook: "https://127.0.0.1/hook/x"), () => Build(prompt: "") })
            Assert.Throws<ApiException>(bad);
    }

    [Fact]
    public void Sdk_hook_events_become_event_lines_with_their_text()
    {
        var now = DateTimeOffset.UnixEpoch;
        using var stop = JsonDocument.Parse(HookRecorder.BuildLine("""{"hook_event_name":"Stop","last_assistant_message":"all done"}""", now));
        Assert.Equal("all done", stop.RootElement.GetProperty("text").GetString());
        using var end = JsonDocument.Parse(HookRecorder.BuildLine("""{"hook_event_name":"SessionEnd","reason":"stopped: the budget of 5 USD is reached"}""", now));
        Assert.Equal("SessionEnd", end.RootElement.GetProperty("event").GetString());
        Assert.Contains("budget of 5 USD", end.RootElement.GetProperty("text").GetString());
        Assert.Equal("stopped", SessionState.Derive(false, true, ["PreToolUse", "SessionEnd"]));
    }
}
