using System.Collections.Concurrent;
using Base.Core;
using Base.Web;
using Dev.Integrations.Runner;
using Microsoft.Extensions.Hosting;

namespace Dev.Work;

/// <summary>
/// Follows the work of the running sessions of the runner and tells the live stream <c>/api/live/work</c> when one changes (a long poll from the app, not a push from the runner: the runner keeps no address of the app and needs no key for it).
/// Every <see cref="ListEvery"/> it reads the sessions (the same link and client as the list of sessions) and keeps one loop per session that is not stopped; a loop asks the runner for the work with the revision it knows and a wait of
/// <see cref="WaitSeconds"/>, and when the revision moves it publishes the region <c>work-&lt;session&gt;</c> on the topic <c>work</c>. A failing runner is asked again after a growing pause (1 s up to 30 s). Nothing is logged: the key never leaves the client.
/// </summary>
public sealed class WorkWatcher(Func<CancellationToken, ValueTask<Result<RunnerAccess>>> open, IRunnerClient runner, LiveHub hub, TimeProvider clock) : BackgroundService
{
    public const string Topic = "work";
    public const int WaitSeconds = 25;
    public static readonly TimeSpan ListEvery = TimeSpan.FromSeconds(10);
    /// <summary>The pause after an answer without a change (a runner that does not wait, or a wait that ran out), so a loop never spins.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    readonly ConcurrentDictionary<Guid, CancellationTokenSource> _loops = [];

    /// <summary>How many sessions are followed now.</summary>
    public int Watching => _loops.Count;

    /// <summary>The pause after the <paramref name="failures"/>-th failure in a row: 1 s, 2 s, 4 s ... at most 30 s.</summary>
    public static TimeSpan Backoff(int failures) => TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Clamp(failures, 1, 6) - 1)));

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try { await RefreshAsync(stop); }
                catch (Exception e) when (e is not OperationCanceledException) { /* the next round tries again */ }
                await Task.Delay(ListEvery, clock, stop);
            }
        }
        catch (OperationCanceledException) { /* stopping */ }
        finally { foreach (var l in _loops.Values) l.Cancel(); }
    }

    /// <summary>Reads the sessions and starts the loop of each one that is not stopped and ends the loop of each one that is gone or stopped. A failed read changes nothing.</summary>
    public async Task RefreshAsync(CancellationToken stop)
    {
        var access = await open(stop);
        if (!access.Ok) return;
        var reply = await runner.SessionsAsync(access.Value!, stop);
        if (!reply.Ok) return;
        var running = reply.Value!.Where(s => s.State != "stopped").Select(s => s.Id).ToHashSet();
        foreach (var (id, cts) in _loops)
            if (!running.Contains(id) && _loops.TryRemove(id, out _)) cts.Cancel();
        foreach (var id in running)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
            if (_loops.TryAdd(id, cts)) _ = Task.Run(() => Poll(id, cts.Token), CancellationToken.None);
            else cts.Dispose();
        }
    }

    async Task Poll(Guid id, CancellationToken ct)
    {
        long? rev = null;      // unknown until the first answer; that one only sets the base
        var failures = 0;
        var region = "work-" + id.ToString("D");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var access = await open(ct);
                var reply = access.Ok ? await runner.WorkAsync(access.Value!, id, rev, rev is null ? 0 : WaitSeconds, ct) : null;
                if (reply is not { Ok: true }) { await Task.Delay(Backoff(++failures), clock, ct); continue; }
                failures = 0;
                var now = reply.Value!.Rev;
                var moved = rev is not null && now != rev;      // it rose, or fell because the runner started again: either way the page must ask again
                if (moved) hub.PublishRegion(Topic, region);
                var quiet = rev is not null && !moved;
                rev = now;
                if (quiet) await Task.Delay(Pause, clock, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception) { try { await Task.Delay(Backoff(++failures), clock, ct); } catch (OperationCanceledException) { return; } }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var l in _loops.Values) l.Cancel();
        await base.StopAsync(cancellationToken);
    }
}
