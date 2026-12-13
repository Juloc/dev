using System.Diagnostics;
using Dev.Runner;

namespace Dev.Runner.Tests;

/// <summary>check_run, version_save, kit_lookup and rule_lookup without a server: a stub for the check command and a temporary git repository.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class BuildLogicTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("build-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    static string Code(Func<Task> a) => Assert.ThrowsAsync<ApiException>(a).GetAwaiter().GetResult().Code;

    static string Git(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return o.Trim();
    }

    string Repo(string branch, bool withRemote = false)
    {
        var dir = Path.Combine(_root, "repo-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        Git(dir, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(dir, "a.txt"), "one");
        Git(dir, "-c", "user.name=T", "-c", "user.email=t@example.com", "add", "-A");
        Git(dir, "-c", "user.name=T", "-c", "user.email=t@example.com", "commit", "-q", "-m", "first");
        if (withRemote)
        {
            var remote = dir + "-remote.git";
            Git(_root, "init", "-q", "--bare", remote);
            Git(dir, "remote", "add", "origin", remote);
        }
        if (branch != "main") Git(dir, "checkout", "-q", "-b", branch);
        File.WriteAllText(Path.Combine(dir, "a.txt"), "two");
        return dir;
    }

    SessionWork Work(string project, BuildSettings? s = null) =>
        new(Guid.NewGuid(), Path.Combine(_root, "state"), TimeSpan.FromSeconds(5), TimeProvider.System, new BuildContext(project, s ?? new BuildSettings()));

    string Stub(string body)
    {
        var path = Path.Combine(_root, "stub-" + Guid.NewGuid().ToString("N")[..6] + ".sh");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    // ---- version_save ----

    [Theory]
    [InlineData("main")]
    [InlineData("dev")]
    public async Task Version_save_is_refused_on_main_and_dev(string branch)
    {
        var dir = Repo(branch);
        var work = Work(dir);
        Assert.Equal("protected_branch", Code(() => work.VersionSaveAsync("try")));
        Assert.Equal("first", Git(dir, "log", "-1", "--format=%s"));
        await Task.CompletedTask;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("two\nlines")]
    [InlineData("bell\u0007")]
    public void Version_save_refuses_a_bad_message(string? message)
    {
        var work = Work(Repo("step-1"));
        Assert.Equal("invalid_input", Code(() => work.VersionSaveAsync(message)));
    }

    [Fact]
    public void Version_message_limit_is_120()
    {
        Assert.Equal(120, BuildTools.Message(new string('x', 120)).Length);
        Assert.Throws<ApiException>(() => BuildTools.Message(new string('x', 121)));
    }

    [Fact]
    public async Task Version_save_commits_with_the_configured_author_and_does_not_push()
    {
        var dir = Repo("step-1", withRemote: true);
        var work = Work(dir, new BuildSettings(GitAuthor: "Test Author <test@example.com>"));
        var v = await work.VersionSaveAsync("second step");
        Assert.Equal("step-1", v.Branch);
        Assert.Equal(v.Hash, Git(dir, "rev-parse", "--short", "HEAD"));
        Assert.Equal("Test Author <test@example.com>", Git(dir, "log", "-1", "--format=%an <%ae>"));
        Assert.Equal("Test Author <test@example.com>", Git(dir, "log", "-1", "--format=%cn <%ce>"));
        Assert.Equal("second step", Git(dir, "log", "-1", "--format=%s"));
        Assert.Equal("", Git(dir + "-remote.git", "for-each-ref"));   // nothing was pushed
        Assert.Single(work.View().Versions);
        Assert.Equal("nothing_to_save", Code(() => work.VersionSaveAsync("again")));
    }

    [Fact]
    public void Git_author_must_look_like_name_and_email()
    {
        Assert.Throws<InvalidOperationException>(() => BuildSettings.FromEnvironment(n => n == "RUNNER_GIT_AUTHOR" ? "no email" : null));
        Assert.Throws<InvalidOperationException>(() => BuildSettings.FromEnvironment(n => n == "RUNNER_GIT_AUTHOR" ? "A <b@example.com>\nX" : null));
        Assert.Equal(BuildSettings.DefaultAuthor, BuildSettings.FromEnvironment(_ => null).GitAuthor);
    }

    // ---- check_run ----

    [Fact]
    public void Failing_lines_are_capped_and_keep_the_tail()
    {
        var all = Enumerable.Range(1, 200).Select(i => i % 2 == 0 ? $"x{i} FAIL" : $"ok {i}").ToList();
        var lines = BuildTools.FailingLines(all);
        Assert.Equal(40, lines.Count);
        Assert.Contains("ok 199", lines);                   // the last 10 are there
        Assert.Contains("x200 FAIL", lines);
        Assert.DoesNotContain("ok 3", lines);               // quiet lines in the middle are not
        Assert.Equal(5, BuildTools.FailingLines(["a FAIL", "fine", "b is red", "tired", "z"]).Count);   // short output: everything is the tail
        var short_ = BuildTools.FailingLines(Enumerable.Range(1, 30).Select(i => i == 5 ? "line FAIL" : i == 6 ? "tired and retired" : "ok " + i).ToList());
        Assert.Equal(11, short_.Count);
        Assert.Equal("line FAIL", short_[0]);
    }

    [Fact]
    public async Task A_red_check_gives_only_failing_lines_and_keeps_the_full_log()
    {
        var args = Path.Combine(_root, "args.txt");
        var stub = Stub($"echo \"$@\" > '{args}'\nfor i in $(seq 1 300); do echo \"noise $i\"; done\necho 'TEST FAIL one'\nfor i in $(seq 1 20); do echo \"after $i\"; done\nexit 1");
        var work = Work(Repo("step-1"), new BuildSettings([stub]));
        var run = await work.CheckRunAsync(false, default);
        Assert.False(run.Green);
        Assert.Equal("--quick", File.ReadAllText(args).Trim());
        Assert.True(run.Lines.Count <= 40);
        Assert.Contains("TEST FAIL one", run.Lines);
        Assert.DoesNotContain("noise 100", run.Lines);
        Assert.Equal(321, File.ReadAllLines(Directory.EnumerateFiles(Path.Combine(_root, "state", "checks"), "*.log", SearchOption.AllDirectories).Single()).Length);
        await work.CheckRunAsync(true, default);
        Assert.Equal("", File.ReadAllText(args).Trim());   // full: no --quick
        Assert.Equal(2, work.View().Checks.Count);
    }

    [Fact]
    public async Task A_green_check_gives_no_lines()
    {
        var work = Work(Repo("step-1"), new BuildSettings([Stub("echo all fine; exit 0")]));
        var run = await work.CheckRunAsync(false, default);
        Assert.True(run.Green);
        Assert.Empty(run.Lines);
    }

    [Fact]
    public async Task A_second_parallel_check_is_refused()
    {
        var work = Work(Repo("step-1"), new BuildSettings([Stub("sleep 2")]));
        var first = work.CheckRunAsync(false, default);
        await Task.Delay(400);
        Assert.Equal("check_running", Code(() => work.CheckRunAsync(false, default)));
        Assert.True((await first).Green);
        Assert.True((await work.CheckRunAsync(false, default)).Green);   // free again afterwards
    }

    [Fact]
    public async Task The_time_limit_stops_the_check()
    {
        var work = Work(Repo("step-1"), new BuildSettings([Stub("echo start; exec sleep 60")], TimeSpan.FromSeconds(1)));
        var sw = Stopwatch.StartNew();
        var run = await work.CheckRunAsync(false, default);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20));
        Assert.True(run.TimedOut);
        Assert.False(run.Green);
    }

    [Fact]
    public async Task Check_history_keeps_the_last_20()
    {
        var work = Work(Repo("step-1"), new BuildSettings([Stub("exit 0")]));
        for (var i = 0; i < 22; i++) await work.CheckRunAsync(false, default);
        Assert.Equal(20, work.View().Checks.Count);
    }

    // ---- lookups ----

    string Project()
    {
        var p = Path.Combine(_root, "proj-" + Guid.NewGuid().ToString("N")[..6]);
        var b = Path.Combine(p, "base");
        Directory.CreateDirectory(Path.Combine(b, "src", "Base.Ui", "Components", "Chips"));
        File.WriteAllText(Path.Combine(b, "RULES-INDEX.md"), "# Rule index\n- AUTH-03 (MUST) A session is a random value.\n- AUTH-04 (MUST) Nothing of a session lives in memory.\n");
        File.WriteAllText(Path.Combine(b, "RULES.md"), "# Rules\n\n- **AUTH-03 (MUST)** A session is a random value. *Why:* reasons.\n  A second line.\n\n- **AUTH-04 (MUST)** Other.\n");
        File.WriteAllText(Path.Combine(b, "GUIDE-CONTENTS.md"), "9-30 ## Make an app\n158-176 ## Chips and tiles\n");
        File.WriteAllText(Path.Combine(b, "src", "Base.Ui", "Components", "Chips", "Chips.cs"), "namespace X;\n/// <summary>A row of chips.</summary>\npublic sealed class Chips { }\n");
        File.WriteAllText(Path.Combine(p, "secret.txt"), "private");
        return p;
    }

    [Fact]
    public void Rule_lookup_gives_the_index_line_and_the_paragraph()
    {
        var text = Lookups.Rule(Project(), "AUTH-03");
        Assert.Contains("- AUTH-03 (MUST)", text);
        Assert.Contains("*Why:* reasons.", text);
        Assert.Contains("A second line.", text);
        Assert.DoesNotContain("AUTH-04", text);
    }

    [Theory]
    [InlineData("../RULES")]
    [InlineData("auth-03")]
    [InlineData("AUTH-3")]
    [InlineData("AUTH-03\nx")]
    [InlineData("../../secret.txt")]
    [InlineData("")]
    [InlineData(null)]
    public void Rule_lookup_refuses_bad_ids(string? id) => Assert.Equal("invalid_input", Assert.Throws<ApiException>(() => Lookups.Rule(Project(), id)).Code);

    [Fact]
    public void Rule_lookup_unknown_rule_is_not_found() => Assert.Equal("not_found", Assert.Throws<ApiException>(() => Lookups.Rule(Project(), "ZZZ-99")).Code);

    [Fact]
    public void Kit_lookup_gives_the_contents_lines_and_the_summary_comment()
    {
        var text = Lookups.Kit(Project(), "chips");
        Assert.Contains("158-176 ## Chips and tiles", text);
        Assert.Contains("/// <summary>A row of chips.</summary>", text);
        Assert.DoesNotContain("namespace", text);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../..")]
    [InlineData("Chips/../..")]
    [InlineData("a/b")]
    [InlineData("Chips1")]
    [InlineData("")]
    [InlineData(null)]
    public void Kit_lookup_refuses_bad_parts(string? part) => Assert.Equal("invalid_input", Assert.Throws<ApiException>(() => Lookups.Kit(Project(), part)).Code);

    [Fact]
    public void Lookups_do_not_follow_links_out_of_base()
    {
        var p = Project();
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "RULES.md"), "- **AUTH-03 (MUST)** stolen\n");
        File.WriteAllText(Path.Combine(outside, "RULES-INDEX.md"), "- AUTH-03 (MUST) stolen\n");
        Directory.Delete(Path.Combine(p, "base"), true);
        Directory.CreateSymbolicLink(Path.Combine(p, "base"), outside);
        Assert.Equal("not_found", Assert.Throws<ApiException>(() => Lookups.Rule(p, "AUTH-03")).Code);
        // a linked file inside a real base/ is refused as well
        var q = Project();
        File.Delete(Path.Combine(q, "base", "RULES.md"));
        File.CreateSymbolicLink(Path.Combine(q, "base", "RULES.md"), Path.Combine(outside, "RULES.md"));
        Assert.DoesNotContain("stolen", Assert.Throws<ApiException>(() => Lookups.Rule(q, "AUTH-03")).Message);
    }

    [Fact]
    public async Task The_tools_are_listed_and_answer_through_mcp()
    {
        var dir = Repo("step-1");
        var work = Work(dir, new BuildSettings([Stub("exit 0")]));
        var list = await Mcp.Handle("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", work, default);
        foreach (var t in new[] { "check_run", "version_save", "kit_lookup", "rule_lookup" }) Assert.Contains($"\"{t}\"", list);
        var r = await Mcp.Handle("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"check_run","arguments":{}}}""", work, default);
        Assert.Contains("green", r);
        var bad = await Mcp.Handle("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"rule_lookup","arguments":{"id":"../x"}}}""", work, default);
        Assert.Contains("\"isError\":true", bad);
    }
}
