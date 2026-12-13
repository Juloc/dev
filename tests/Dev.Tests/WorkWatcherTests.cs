using System.Collections.Concurrent;
using Base.Core;
using Base.Web;
using Dev.Integrations.Runner;
using Dev.Work;

namespace Dev.Tests;

/// <summary>The watcher of the work with a runner in memory, a recording LiveHub (a real one with a subscriber) and a clock the test moves: it publishes once per revision change, follows the running sessions, and backs off on a failure.</summary>
public class WorkWatcherTests
{
    private static readonly RunnerAccess Access = new("http://192.0.2.10:8780", "key-not-real");
    private static readonly Guid A = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"), B = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private readonly List<Timer> _timers = [];
        public override DateTimeOffset GetUtcNow() => _now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var t = new Timer(this, callback, state, dueTime);
            lock (_timers) _timers.Add(t);
            return t;
        }
        public void Advance(TimeSpan by)
        {
            Timer[] due;
            lock (_timers) { _now += by; due = [.. _timers.Where(t => t.Due is { } d && d <= _now)]; foreach (var t in due) _timers.Remove(t); }
            foreach (var t in due) t.Fire();
        }
        private sealed class Timer(Clock clock, TimerCallback callback, object? state, TimeSpan due) : ITimer
        {
            public DateTimeOffset? Due { get; private set; } = due == Timeout.InfiniteTimeSpan ? null : clock._now + due;
            public void Fire() { Due = null; callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) { Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime; return true; }
            public void Dispose() { lock (clock._timers) clock._timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class Runner : IRunnerClient
    {
        public List<RunnerSession> Sessions { get; } = [];
        public bool SessionsFail { get; set; }
        public bool WorkFail { get; set; }
        public int SessionCalls, WorkCalls;
        public ConcurrentBag<string> Asked { get; } = [];
        private readonly Dictionary<Guid, long> _rev = [];
        private readonly Dictionary<Guid, TaskCompletionSource> _signal = [];
        private readonly object _gate = new();
        public List<Guid> Stopped { get; } = [];

        public void Bump(Guid id)
        {
            lock (_gate) { _rev[id] = _rev.GetValueOrDefault(id) + 1; if (_signal.Remove(id, out var s)) s.TrySetResult(); }
        }

        public void Reset(Guid id)
        {
            lock (_gate) { _rev[id] = 0; if (_signal.Remove(id, out var s)) s.TrySetResult(); }
        }

        public async Task<RunnerReply<RunnerWork>> WorkAsync(RunnerAccess access, Guid id, long? after, int waitSeconds, CancellationToken ct)
        {
            Interlocked.Increment(ref WorkCalls);
            Asked.Add($"{id}:{after}:{waitSeconds}");
            if (WorkFail) return RunnerReply<RunnerWork>.Fail(RunnerCodes.Offline);
            Task wait;
            lock (_gate)
            {
                if (waitSeconds == 0 || _rev.GetValueOrDefault(id) > after) return Reply(id);
                if (!_signal.TryGetValue(id, out var s)) _signal[id] = s = new(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = s.Task;
            }
            try { await wait.WaitAsync(ct); }
            catch (OperationCanceledException) { lock (_gate) Stopped.Add(id); throw; }
            return Reply(id);
        }

        private RunnerReply<RunnerWork> Reply(Guid id) { lock (_gate) return RunnerReply<RunnerWork>.Of(new RunnerWork([], "", null, [], Rev: _rev.GetValueOrDefault(id))); }

        public Task<RunnerReply<IReadOnlyList<RunnerSession>>> SessionsAsync(RunnerAccess a, CancellationToken ct)
        {
            Interlocked.Increment(ref SessionCalls);
            return Task.FromResult(SessionsFail ? RunnerReply<IReadOnlyList<RunnerSession>>.Fail(RunnerCodes.Offline) : RunnerReply<IReadOnlyList<RunnerSession>>.Of([.. Sessions]));
        }

        static T No<T>() => throw new NotSupportedException();
        public Task<RunnerReply<string>> HealthAsync(RunnerAccess a, CancellationToken ct) => No<Task<RunnerReply<string>>>();
        public Task<RunnerReply<IReadOnlyList<string>>> AccountsAsync(RunnerAccess a, CancellationToken ct) => No<Task<RunnerReply<IReadOnlyList<string>>>>();
        public Task<RunnerReply<IReadOnlyList<string>>> ProjectsAsync(RunnerAccess a, CancellationToken ct) => No<Task<RunnerReply<IReadOnlyList<string>>>>();
        public Task<RunnerReply<RunnerSession>> StartAsync(RunnerAccess a, StartSessionInput i, CancellationToken ct) => No<Task<RunnerReply<RunnerSession>>>();
        public Task<RunnerReply<RunnerSession>> StopAsync(RunnerAccess a, Guid id, CancellationToken ct) => No<Task<RunnerReply<RunnerSession>>>();
        public Task<RunnerReply<IReadOnlyList<RunnerEvent>>> EventsAsync(RunnerAccess a, Guid id, int after, CancellationToken ct) => No<Task<RunnerReply<IReadOnlyList<RunnerEvent>>>>();
        public Task<RunnerReply<bool>> AnswerAsync(RunnerAccess a, Guid id, string q, string? c, string? t, CancellationToken ct) => No<Task<RunnerReply<bool>>>();
        public Task<RunnerReply<byte[]>> ShotAsync(RunnerAccess a, Guid id, string r, string f, CancellationToken ct) => No<Task<RunnerReply<byte[]>>>();
        public Task<RunnerReply<bool>> SettleRequestAsync(RunnerAccess a, Guid id, string r, bool c, CancellationToken ct) => No<Task<RunnerReply<bool>>>();
        public Task<RunnerReply<IReadOnlyList<RunnerTool>>> ToolsAsync(RunnerAccess a, CancellationToken ct) => No<Task<RunnerReply<IReadOnlyList<RunnerTool>>>>();
        public Task<RunnerReply<RunnerTool>> UpdateToolAsync(RunnerAccess a, string n, CancellationToken ct) => No<Task<RunnerReply<RunnerTool>>>();
        public Task<RunnerReply<RunnerTool>> RollbackToolAsync(RunnerAccess a, string n, CancellationToken ct) => No<Task<RunnerReply<RunnerTool>>>();
        public Task<RunnerReply<RunnerTool>> SetToolAutoAsync(RunnerAccess a, string n, bool on, CancellationToken ct) => No<Task<RunnerReply<RunnerTool>>>();
    }

    private static RunnerSession Session(Guid id, string state = "running") => new(id, "demo", "one", "n", state, null, null, "");

    private static (WorkWatcher Watcher, Runner Runner, Clock Clock, LiveSubscription Events) Make()
    {
        var runner = new Runner();
        var clock = new Clock();
        var hub = new LiveHub();
        var events = hub.Subscribe(WorkWatcher.Topic);
        return (new WorkWatcher(_ => ValueTask.FromResult((Result<RunnerAccess>)Access), runner, hub, clock), runner, clock, events);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(10);
        Assert.True(done(), "the condition did not become true in time");
    }

    private static async Task Settle() => await Task.Delay(100);

    private static List<LiveEvent> Drain(LiveSubscription s)
    {
        var list = new List<LiveEvent>();
        while (s.Reader.TryRead(out var e)) list.Add(e);
        return list;
    }

    [Fact]
    public async Task It_publishes_the_region_once_for_each_change_of_the_revision()
    {
        var (w, runner, _, events) = Make();
        runner.Sessions.Add(Session(A));
        await w.RefreshAsync(default);
        await Until(() => runner.WorkCalls >= 2);                  // the base, then the long poll
        await Settle();
        Assert.Empty(Drain(events));                                // the first answer only sets the base
        Assert.Contains($"{A}:0:25", runner.Asked);                 // the long poll asks with the known revision and the wait of 25 s
        runner.Bump(A);
        await Until(() => events.Reader.Count > 0);
        await Settle();
        var one = Drain(events);
        Assert.Single(one);
        Assert.Equal(("region", "work-" + A.ToString("D")), (one[0].Name, one[0].Data));
        await Settle();
        Assert.Empty(Drain(events));                                // no change, no event
        runner.Bump(A);
        await Until(() => events.Reader.Count > 0);
        await w.StopAsync(default);
    }

    [Fact]
    public async Task It_starts_a_loop_for_a_new_session_and_ends_it_when_the_session_stops()
    {
        var (w, runner, _, _) = Make();
        runner.Sessions.Add(Session(A));
        await w.RefreshAsync(default);
        Assert.Equal(1, w.Watching);
        runner.Sessions.Add(Session(B, "waiting"));
        await w.RefreshAsync(default);
        Assert.Equal(2, w.Watching);
        await Until(() => runner.Asked.Any(x => x.StartsWith(B.ToString())));
        runner.Sessions[0] = Session(A, "stopped");
        await w.RefreshAsync(default);
        Assert.Equal(1, w.Watching);
        await Until(() => runner.Stopped.Contains(A));              // the poll of the stopped session was ended
        runner.Sessions.Clear();
        await w.RefreshAsync(default);
        Assert.Equal(0, w.Watching);
        await Until(() => runner.Stopped.Contains(B));
        await w.StopAsync(default);
    }

    [Fact]
    public async Task A_failed_list_keeps_the_loops()
    {
        var (w, runner, _, _) = Make();
        runner.Sessions.Add(Session(A));
        await w.RefreshAsync(default);
        runner.SessionsFail = true;
        await w.RefreshAsync(default);
        Assert.Equal(1, w.Watching);
        await w.StopAsync(default);
    }

    [Fact]
    public async Task It_reads_the_sessions_every_ten_seconds()
    {
        var (w, runner, clock, _) = Make();
        await w.StartAsync(default);
        await Until(() => runner.SessionCalls == 1);
        clock.Advance(TimeSpan.FromSeconds(9));
        await Settle();
        Assert.Equal(1, runner.SessionCalls);
        clock.Advance(TimeSpan.FromSeconds(1));
        await Until(() => runner.SessionCalls == 2);
        await w.StopAsync(default);
    }

    [Fact]
    public async Task A_failing_runner_is_asked_again_after_a_growing_pause()
    {
        var (w, runner, clock, _) = Make();
        runner.WorkFail = true;
        runner.Sessions.Add(Session(A));
        await w.RefreshAsync(default);
        await Until(() => runner.WorkCalls == 1);
        foreach (var (pause, calls) in new[] { (1, 2), (2, 3), (4, 4) })
        {
            clock.Advance(TimeSpan.FromSeconds(pause) - TimeSpan.FromMilliseconds(1));
            await Settle();
            Assert.Equal(calls - 1, runner.WorkCalls);              // not yet
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await Until(() => runner.WorkCalls == calls);
        }
        await w.StopAsync(default);
    }

    [Fact]
    public void The_pause_grows_from_one_second_to_thirty()
    {
        Assert.Equal([1, 2, 4, 8, 16, 30, 30], new[] { 1, 2, 3, 4, 5, 6, 7 }.Select(n => (int)WorkWatcher.Backoff(n).TotalSeconds));
        Assert.Equal(TimeSpan.FromSeconds(1), WorkWatcher.Backoff(0));
    }

    [Fact]
    public async Task A_runner_that_starts_over_counts_as_a_change()
    {
        var (w, runner, _, events) = Make();
        runner.Sessions.Add(Session(A));
        runner.Bump(A); runner.Bump(A);
        await w.RefreshAsync(default);
        await Until(() => runner.WorkCalls >= 2);
        Assert.Empty(Drain(events));
        runner.Reset(A);                                            // the revision falls to 0
        await Until(() => events.Reader.Count > 0);
        await w.StopAsync(default);
    }
}
