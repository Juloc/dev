using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Dev.Runner;

/// <summary>The settings of the build-loop tools (check_run, version_save). They come from the environment: RUNNER_CHECK_CMD, RUNNER_CHECK_TIMEOUT_MINUTES, RUNNER_GIT_AUTHOR.</summary>
public sealed partial record BuildSettings(string[]? CheckCmd = null, TimeSpan? CheckTimeout = null, string GitAuthor = BuildSettings.DefaultAuthor)
{
    public const string DefaultAuthor = "Juloc <25334456+Juloc@users.noreply.github.com>";
    public TimeSpan CheckLimit => CheckTimeout ?? TimeSpan.FromMinutes(30);

    public static BuildSettings FromEnvironment(Func<string, string?> get)
    {
        var cmd = get("RUNNER_CHECK_CMD") is { Length: > 0 } c ? c.Split(' ', StringSplitOptions.RemoveEmptyEntries) : null;
        TimeSpan? limit = get("RUNNER_CHECK_TIMEOUT_MINUTES") is { Length: > 0 } m
            ? int.TryParse(m, out var min) && min is >= 1 and <= 240 ? TimeSpan.FromMinutes(min) : throw new InvalidOperationException("RUNNER_CHECK_TIMEOUT_MINUTES must be 1 to 240")
            : null;
        var author = get("RUNNER_GIT_AUTHOR") is { Length: > 0 } a ? a : DefaultAuthor;
        Author(author);
        return new BuildSettings(cmd, limit, author);
    }

    [GeneratedRegex(@"^(?<n>[^<>\r\n]+?) <(?<e>[^<>\s]+)>$")]
    private static partial Regex AuthorRx();

    /// <summary>"Name &lt;email&gt;" split into name and email; anything else is refused.</summary>
    public static (string Name, string Email) Author(string text)
    {
        var m = AuthorRx().Match(text);
        if (!m.Success || text.Any(char.IsControl)) throw new InvalidOperationException("RUNNER_GIT_AUTHOR must look like: Name <email>");
        return (m.Groups["n"].Value, m.Groups["e"].Value);
    }
}

/// <summary>What one session needs for the build tools: its project folder and the settings.</summary>
public sealed record BuildContext(string ProjectDir, BuildSettings Settings, ShotSettings? Shots = null);

public sealed record CheckRun(string Time, bool Green, int Seconds, bool Full, bool TimedOut, IReadOnlyList<string> Lines, string Log);
public sealed record VersionInfo(string Time, string Hash, string Message, string Branch);

/// <summary>check_run and version_save: programs are started with an argument list, never a shell string; nothing is ever pushed.</summary>
public static partial class BuildTools
{
    public const int MaxFailLines = 40, TailLines = 10, MaxLineLength = 300, MaxMessage = 120;
    const long MaxLogBytes = 20 * 1024 * 1024;
    static readonly string[] ProtectedBranches = ["main", "dev"];

    // ---- check_run ----

    /// <summary>The command: the configured one, or devq with nice 10 around base/tools/check.sh of the project; "--quick" unless full.</summary>
    public static List<string> CheckArgv(BuildContext b, bool full)
    {
        var argv = b.Settings.CheckCmd is { Length: > 0 } c
            ? [.. c]
            : new List<string> { "devq", "nice", "-n", "10", Path.Combine(b.ProjectDir, "base", "tools", "check.sh") };
        if (!full) argv.Add("--quick");
        return argv;
    }

    /// <summary>At most 40 lines: the last 10 and, in front of them, the lines with FAIL or the word red (the first ones when there are many).</summary>
    public static IReadOnlyList<string> FailingLines(IReadOnlyList<string> all)
    {
        var tailStart = Math.Max(0, all.Count - TailLines);
        var chosen = new SortedSet<int>(Enumerable.Range(tailStart, all.Count - tailStart));
        foreach (var i in Enumerable.Range(0, tailStart))
        {
            if (chosen.Count >= MaxFailLines) break;
            if (all[i].Contains("FAIL", StringComparison.Ordinal) || RedWord().IsMatch(all[i])) chosen.Add(i);
        }
        return [.. chosen.Select(i => Clip(all[i])).Where(s => s.Length > 0)];
    }

    [GeneratedRegex(@"\b(red|RED)\b")]
    private static partial Regex RedWord();

    static string Clip(string s)
    {
        s = new string(s.Where(c => !char.IsControl(c) || c == '\t').ToArray()).TrimEnd();
        return s.Length <= MaxLineLength ? s : s[..MaxLineLength];
    }

    public static async Task<(CheckRun Run, string LogPath)> Check(BuildContext b, string stateDir, Guid session, bool full, TimeProvider clock, CancellationToken ct)
    {
        var dir = Path.Combine(stateDir, "checks", session.ToString("D"));
        Directory.CreateDirectory(dir);
        var started = clock.GetUtcNow();
        var logName = started.ToString("yyyyMMddTHHmmssfff") + ".log";
        var logPath = Path.Combine(dir, logName);
        int exit;
        bool timedOut;
        var watch = Stopwatch.StartNew();
        await using (var log = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.Read))
            (exit, timedOut) = await Exec(CheckArgv(b, full), b.ProjectDir, log, MaxLogBytes, b.Settings.CheckLimit, ct);
        var green = exit == 0 && !timedOut;
        IReadOnlyList<string> lines = [];
        if (!green)
        {
            lines = FailingLines(File.ReadLines(logPath).ToList());
            if (timedOut) lines = [.. lines.TakeLast(MaxFailLines - 1), $"the check was stopped after {(int)b.Settings.CheckLimit.TotalMinutes} minutes"];
            else if (lines.Count == 0 && exit < 0) lines = ["the check could not be started"];
        }
        return (new CheckRun(started.ToString("O"), green, (int)watch.Elapsed.TotalSeconds, full, timedOut, lines, logName), logPath);
    }

    /// <summary>Runs a program with an argument list; stdout and stderr go to <paramref name="sink"/> (at most <paramref name="cap"/> bytes). On timeout or cancel the whole process tree is killed. Exit -1 when the program cannot start.</summary>
    internal static async Task<(int Exit, bool TimedOut)> Exec(IReadOnlyList<string> argv, string dir, Stream sink, long cap, TimeSpan limit, CancellationToken ct, IReadOnlyDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(argv[0]) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (var a in argv.Skip(1)) psi.ArgumentList.Add(a);
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;
        Process p;
        try { p = Process.Start(psi)!; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return (-1, false); }
        using (p)
        {
            p.StandardInput.Close();
            var gate = new object();
            long written = 0;
            async Task Pump(StreamReader r)
            {
                var buf = new char[4096];
                int n;
                while ((n = await r.ReadAsync(buf)) > 0)
                {
                    var bytes = Encoding.UTF8.GetBytes(buf, 0, n);
                    lock (gate)
                    {
                        if (written >= cap) continue;
                        var take = (int)Math.Min(bytes.Length, cap - written);
                        sink.Write(bytes, 0, take);
                        written += take;
                    }
                }
            }
            var pumps = Task.WhenAll(Pump(p.StandardOutput), Pump(p.StandardError));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(limit);
            var timedOut = false;
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                timedOut = !ct.IsCancellationRequested;
                try { p.Kill(true); } catch (InvalidOperationException) { }
                await p.WaitForExitAsync(CancellationToken.None);
            }
            try { await pumps.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
            lock (gate) sink.Flush();
            if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
            return (p.ExitCode, timedOut);
        }
    }

    // ---- version_save ----

    /// <summary>One line, 1 to 120 characters, no control character (a new line is refused, not turned into a space).</summary>
    public static string Message(string? message)
    {
        if (message is null || message.Trim().Length == 0) throw new ApiException(400, "invalid_input", "the message is missing");
        message = message.Trim();
        if (message.Length > MaxMessage) throw new ApiException(400, "invalid_input", $"the message is longer than {MaxMessage} characters");
        if (message.Any(char.IsControl)) throw new ApiException(400, "invalid_input", "the message must be one line without control characters");
        return message;
    }

    static async Task<(int Exit, string Output)> Git(BuildContext b, params string[] args)
    {
        var (name, email) = BuildSettings.Author(b.Settings.GitAuthor);
        var argv = new List<string> { "git", "-c", "user.name=" + name, "-c", "user.email=" + email, "-c", "commit.gpgsign=false" };
        argv.AddRange(args);
        using var ms = new MemoryStream();
        var (exit, _) = await Exec(argv, b.ProjectDir, ms, 64 * 1024, TimeSpan.FromMinutes(2), CancellationToken.None,
            new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0", ["GIT_EDITOR"] = "true" });
        return (exit, Encoding.UTF8.GetString(ms.ToArray()).Trim());
    }

    /// <summary>Commits everything in the project on the session's own branch. Refused on main and dev (and with no branch). Never pushes.</summary>
    public static async Task<VersionInfo> Save(BuildContext b, string? message, TimeProvider clock)
    {
        message = Message(message);
        var (e1, branch) = await Git(b, "symbolic-ref", "--short", "-q", "HEAD");
        if (e1 != 0 || branch.Length == 0) throw new ApiException(409, "no_branch", "the project is not on a branch; a session works on its own branch");
        if (ProtectedBranches.Contains(branch)) throw new ApiException(409, "protected_branch", $"a session never saves on {branch}; work on its own branch");
        var (e2, o2) = await Git(b, "add", "-A");
        if (e2 != 0) throw new ApiException(500, "git_failed", "git add failed: " + Tail(o2));
        var (e3, status) = await Git(b, "status", "--porcelain");
        if (e3 == 0 && status.Length == 0) throw new ApiException(409, "nothing_to_save", "there is nothing to save");
        var (e4, o4) = await Git(b, "commit", "--no-edit", "-m", message);
        if (e4 != 0) throw new ApiException(500, "git_failed", "git commit failed: " + Tail(o4));
        var (e5, hash) = await Git(b, "rev-parse", "--short", "HEAD");
        if (e5 != 0 || hash.Length == 0) throw new ApiException(500, "git_failed", "the commit has no hash");
        return new VersionInfo(clock.GetUtcNow().ToString("O"), hash, message, branch);
    }

    static string Tail(string s) => s.Length <= 300 ? s : s[^300..];
}
