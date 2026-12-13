using System.Diagnostics;

namespace Dev.Runner.Tools;

/// <summary>
/// The nightly update: at the configured time each tool with "automatic" on gets its update, one after another, each in its own process (<c>devq nice -n 10 &lt;runner&gt; tools update &lt;tool&gt;</c>, C-08).
/// The time comes from the <see cref="TimeProvider"/>, so a test can drive it.
/// </summary>
public sealed class ToolNightly(ToolManager tools, TimeProvider clock)
{
    /// <summary>The next moment after <paramref name="now"/> (local time) that is the configured time of day.</summary>
    public static DateTimeOffset NextRun(DateTimeOffset now, TimeSpan at, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var next = new DateTimeOffset(local.Date + at, local.Offset);
        if (next <= local) next = new DateTimeOffset(local.Date.AddDays(1) + at, local.Offset);
        return TimeZoneInfo.ConvertTime(next, zone);
    }

    public async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var now = clock.GetUtcNow();
            try { await Task.Delay(NextRun(now, tools.Config.NightlyAt, clock.LocalTimeZone) - now, clock, ct); }
            catch (OperationCanceledException) { return; }
            await RunOnce(ct);
        }
    }

    /// <summary>Starts the update of every automatic tool, one at a time; returns the names it started. A job that cannot start or ends with an error is written to the tool's last error.</summary>
    public async Task<IReadOnlyList<string>> RunOnce(CancellationToken ct)
    {
        var started = new List<string>();
        foreach (var status in tools.List().Where(s => s.Automatic))
        {
            started.Add(status.Name);
            var command = tools.Config.NightlyCommand;
            var psi = new ProcessStartInfo(command[0]) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
            foreach (var a in command.Skip(1).Concat(["tools", "update", status.Name])) psi.ArgumentList.Add(a);
            try
            {
                using var p = Process.Start(psi) ?? throw new IOException("did not start");
                p.StandardInput.Close();
                _ = p.StandardOutput.ReadToEndAsync(ct);
                _ = p.StandardError.ReadToEndAsync(ct);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(tools.Config.NightlyJobWait);
                try { await p.WaitForExitAsync(limit.Token); }
                catch (OperationCanceledException) { try { p.Kill(true); } catch (InvalidOperationException) { } if (ct.IsCancellationRequested) throw; tools.NoteError(status.Name, "the nightly update ran too long"); }
                if (p.HasExited && p.ExitCode != 0 && tools.Status(ToolManager.Def(status.Name)).LastError is null) tools.NoteError(status.Name, "the nightly update ended with " + p.ExitCode);
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { tools.NoteError(status.Name, "the nightly update could not start"); }
        }
        return started;
    }
}

/// <summary>The command line of the program: <c>tools list</c> and <c>tools update &lt;tool&gt;</c> (what the nightly job starts). Exit 0 when the tool is up to date or was updated, 1 when the update failed, 2 for a wrong call.</summary>
public static class ToolsCli
{
    public static async Task<int> Run(string[] args, ToolManager tools, TextWriter output)
    {
        if (args.Length == 1 && args[0] == "list")
        {
            foreach (var s in tools.List()) output.WriteLine($"{s.Name} {s.Version ?? "-"} newest={s.Newest ?? "-"} auto={s.Automatic} error={s.LastError ?? "-"}");
            return 0;
        }
        if (args.Length != 2 || args[0] != "update" || ToolRegistry.Find(args[1]) is null) { output.WriteLine("usage: tools list | tools update <tool>"); return 2; }
        try
        {
            var status = await tools.UpdateAsync(args[1]);
            output.WriteLine($"{status.Name} {status.Version ?? "-"}" + (status.LastError is { } e ? " error: " + e : ""));
            return status.LastError is null ? 0 : 1;
        }
        catch (ApiException e) { output.WriteLine(e.Code); return 1; }
    }
}
