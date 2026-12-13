using System.Diagnostics;

namespace Dev.Runner;

/// <summary>tmux, always started with an argument list (never a shell string).</summary>
public sealed class Tmux(RunnerConfig config)
{
    public static string SessionName(Guid id) => "wb-" + id.ToString("N")[..8];

    IEnumerable<string> Prefix() => config.TmuxSocket is { } s ? ["-L", s] : [];

    public static List<string> NewSessionArgs(string name, string dir, IReadOnlyDictionary<string, string> env, string binary, IEnumerable<string> engineArgs)
    {
        var a = new List<string> { "new-session", "-d", "-s", name, "-c", dir };
        foreach (var (k, v) in env) { a.Add("-e"); a.Add($"{k}={v}"); }
        a.Add("--");
        a.Add(binary);
        a.AddRange(engineArgs);
        return a;
    }

    public (int Code, string Out) Run(IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(config.TmuxBinary) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in Prefix().Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("tmux did not start");
        p.StandardInput.Close();
        var err = p.StandardError.ReadToEndAsync();
        var o = p.StandardOutput.ReadToEnd();
        if (!p.WaitForExit(15000)) { try { p.Kill(); } catch (InvalidOperationException) { } }
        return (p.ExitCode, o + (p.ExitCode == 0 ? "" : err.Result));
    }

    public HashSet<string> Alive()
    {
        var (code, o) = Run(["list-sessions", "-F", "#{session_name}"]);
        return code == 0 ? o.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToHashSet() : [];
    }

    public void Kill(string name) => Run(["kill-session", "-t", "=" + name]);
}
