using System.Collections.Concurrent;
using System.Text.Json;

namespace Dev.Runner;

public sealed record PlanStepInput(string? Id, string? Title);
public sealed record QuestionInput(string? Id, string? Text, List<string>? Choices, string? Recommended);

public sealed record PlanStep(string Id, string Title, string State, string Note);
public sealed record Question(string Id, string Text, IReadOnlyList<string> Choices, string? Recommended, string Mode);
public sealed record OpenQuestion(string Id, string Text, IReadOnlyList<string> Choices, string? Recommended, string Mode, string Asked);
public sealed record LiveLine(string Text, string? Time);
public sealed record WorkView(IReadOnlyList<PlanStep> Plan, LiveLine Live, IReadOnlyList<OpenQuestion> Questions, IReadOnlyList<CheckRun> Checks, IReadOnlyList<VersionInfo> Versions, IReadOnlyList<ShotRun> Shots, IReadOnlyList<InstallRequest> Requests, long Rev = 0);
/// <summary>The agent's wish to install or update an app of the store; only the owner's confirmation on the page does anything. Kind is install or update, State is open, confirmed or declined.</summary>
public sealed record InstallRequest(string Id, string Kind, string App, string Asked, string State);
public sealed record SettleRequest(string? State);
public sealed record AnswerItem(string Id, string Answer);
public sealed record AskResult(bool TimedOut, IReadOnlyList<AnswerItem> Answers);
public sealed record AnswerRequest(string? QuestionId, string? Choice, string? Text);

/// <summary>
/// What the agent reported through the tools of one session: the plan, the live line and the open questions. Kept in memory (a restart of the runner starts it empty; the events stay in the event file).
/// All changes go through one lock; <see cref="Ask"/> waits outside it.
/// </summary>
public sealed class SessionWork(Guid id, string stateDir, TimeSpan askTimeout, TimeProvider clock, BuildContext? build = null)
{
    public const int MaxChecks = 20, MaxVersions = 50;
    readonly List<ShotRun> _shots = [];
    readonly ShotTools _shotTools = new(build?.Shots ?? new ShotSettings(), stateDir, clock);
    readonly SemaphoreSlim _checkGate = new(1, 1);
    readonly List<CheckRun> _checks = [];
    readonly List<VersionInfo> _versions = [];
    public const int MaxOpenQuestions = 20, MaxOpenRequests = 5, MaxRequestsKept = 20;
    readonly List<InstallRequest> _requests = [];
    readonly object _gate = new();
    long _rev;
    TaskCompletionSource _changed = NewSignal();
    List<PlanStep> _plan = [];
    LiveLine _live = new("", null);
    readonly Dictionary<string, (Batch Batch, Question Q, string Asked)> _open = [];

    static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>One more change: the revision rises and everyone who waits for a change is woken (the signal is replaced for the next wait). Call it under <c>_gate</c>.</summary>
    void Changed()
    {
        _rev++;
        var old = _changed;
        _changed = NewSignal();
        old.TrySetResult();
    }

    /// <summary>The view at once when its revision is above <paramref name="after"/>; else waits until a change or <paramref name="wait"/> is over (the clock's time), then the current view. The caller's token ends the wait with an <see cref="OperationCanceledException"/>.</summary>
    public async Task<WorkView> WaitView(long after, TimeSpan wait, CancellationToken ct)
    {
        Task signal;
        lock (_gate)
        {
            if (_rev > after || wait <= TimeSpan.Zero) return View();
            signal = _changed.Task;
        }
        try { await signal.WaitAsync(wait, clock, ct); }
        catch (TimeoutException) { /* no change in time: the current view */ }
        return View();
    }

    sealed class Batch(IReadOnlyList<Question> questions)
    {
        public IReadOnlyList<Question> Questions { get; } = questions;
        public Dictionary<string, string> Answers { get; } = [];
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    void Emit(string ev, string text)
    {
        try { HookRecorder.Append(stateDir, id, JsonSerializer.Serialize(new { time = clock.GetUtcNow().ToString("O"), @event = ev, tool = (string?)null, text = text.Length > HookRecorder.MaxText ? text[..HookRecorder.MaxText] : text })); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the memory state stays right; the event is lost */ }
    }

    public void SetPlan(IReadOnlyList<PlanStep> steps)
    {
        lock (_gate) { _plan = [.. steps]; Changed(); }
        Emit("Werkstatt.plan", $"{steps.Count} steps");
    }

    public PlanStep UpdateStep(string stepId, string state, string note)
    {
        PlanStep step;
        lock (_gate)
        {
            var i = _plan.FindIndex(s => s.Id == stepId);
            if (i < 0) throw new ApiException(400, "invalid_input", $"there is no step {stepId}; set the plan first");
            step = _plan[i] with { State = state, Note = note };
            _plan[i] = step;
            Changed();
        }
        Emit("Werkstatt.step", $"{stepId} {state}" + (note.Length > 0 ? ": " + note : ""));
        return step;
    }

    public void Progress(string text)
    {
        lock (_gate) { _live = new LiveLine(text, clock.GetUtcNow().ToString("O")); Changed(); }
        Emit("Werkstatt.progress", text);
    }

    /// <summary>Puts the questions on the page and waits until every one is answered, the time is up or the caller goes away. A timeout gives what was answered so far; the unanswered questions are closed.</summary>
    public async Task<AskResult> Ask(IReadOnlyList<Question> questions, CancellationToken ct)
    {
        var batch = new Batch(questions);
        lock (_gate)
        {
            if (_open.Count + questions.Count > MaxOpenQuestions) throw new ApiException(409, "too_many_questions", "too many questions are open");
            foreach (var q in questions)
                if (_open.ContainsKey(q.Id)) throw new ApiException(400, "invalid_input", $"the question {q.Id} is still open");
            var asked = clock.GetUtcNow().ToString("O");
            foreach (var q in questions) _open[q.Id] = (batch, q, asked);
            Changed();
        }
        Emit("Werkstatt.ask", questions.Count == 1 ? questions[0].Text : $"{questions.Count} questions");
        var timedOut = false;
        try { await batch.Done.Task.WaitAsync(askTimeout, clock, ct); }
        catch (TimeoutException) { timedOut = true; }
        catch (OperationCanceledException) { timedOut = true; }
        lock (_gate)
        {
            if (questions.Any(q => _open.ContainsKey(q.Id))) Changed();
            foreach (var q in questions) _open.Remove(q.Id);
            return new AskResult(timedOut, [.. questions.Where(q => batch.Answers.ContainsKey(q.Id)).Select(q => new AnswerItem(q.Id, batch.Answers[q.Id]))]);
        }
    }

    /// <summary>The page's answer to one open question. An id that is not open (unknown, answered, timed out) is refused.</summary>
    public void Answer(string? questionId, string? choice, string? text)
    {
        string answer;
        lock (_gate)
        {
            if (questionId is null || !_open.TryGetValue(questionId, out var entry)) throw new ApiException(404, "unknown_question", "no such open question");
            answer = Validation.Answer(entry.Q, choice, text);
            entry.Batch.Answers[questionId] = answer;
            _open.Remove(questionId);
            Changed();
            if (entry.Batch.Questions.All(q => entry.Batch.Answers.ContainsKey(q.Id))) entry.Batch.Done.TrySetResult();
        }
        Emit("Werkstatt.answer", $"{questionId}: {answer}");
    }

    /// <summary>install_request / update_request: only records that the agent asks; nothing is installed here. At most 5 open, one open per app and kind.</summary>
    public InstallRequest Request(string kind, string? app)
    {
        var clean = Validation.AppId(app);
        InstallRequest r;
        lock (_gate)
        {
            if (_requests.Count(x => x.State == "open") >= MaxOpenRequests) throw new ApiException(409, "too_many_requests", "too many requests are open");
            if (_requests.Any(x => x.State == "open" && x.Kind == kind && x.App == clean)) throw new ApiException(409, "request_open", $"a {kind} request for {clean} is already open");
            r = new InstallRequest("r" + Guid.NewGuid().ToString("N")[..12], kind, clean, clock.GetUtcNow().ToString("O"), "open");
            _requests.Add(r);
            Changed();
        }
        Emit("Werkstatt.request", $"{kind} {clean} ({r.Id})");
        return r;
    }

    /// <summary>The page marks an open request confirmed or declined. An unknown or already settled one is refused (404 unknown_request).</summary>
    public InstallRequest Settle(string? requestId, string? state)
    {
        if (state is not ("confirmed" or "declined")) throw new ApiException(400, "invalid_input", "state must be confirmed or declined");
        InstallRequest r;
        lock (_gate)
        {
            var i = _requests.FindIndex(x => x.Id == requestId && x.State == "open");
            if (requestId is null || i < 0) throw new ApiException(404, "unknown_request", "no such open request");
            r = _requests[i] with { State = state };
            _requests[i] = r;
            Changed();
        }
        Emit("Werkstatt.request_settled", $"{r.Kind} {r.App} {state}");
        return r;
    }

    public WorkView View()
    {
        lock (_gate)
            return new WorkView([.. _plan], _live,
                [.. _open.Values.OrderBy(v => v.Asked, StringComparer.Ordinal).Select(v => new OpenQuestion(v.Q.Id, v.Q.Text, v.Q.Choices, v.Q.Recommended, v.Q.Mode, v.Asked))],
                [.. _checks], [.. _versions], [.. _shots], [.. _requests.TakeLast(MaxRequestsKept)], _rev);
    }

    BuildContext Build() => build ?? throw new ApiException(409, "no_project", "this session has no project folder");

    /// <summary>check_run: one check at a time per session (a second call is refused while one runs). The run is kept (last 20) and written as the event Werkstatt.check.</summary>
    public async Task<CheckRun> CheckRunAsync(bool full, CancellationToken ct)
    {
        var b = Build();
        if (!await _checkGate.WaitAsync(0, CancellationToken.None)) throw new ApiException(409, "check_running", "a check of this session is still running");
        try
        {
            var (run, _) = await BuildTools.Check(b, stateDir, id, full, clock, ct);
            lock (_gate) { _checks.Add(run); if (_checks.Count > MaxChecks) _checks.RemoveAt(0); Changed(); }
            Emit("Werkstatt.check", $"{(run.Green ? "green" : "red")} in {run.Seconds}s" + (run.Green ? "" : $", {run.Lines.Count} lines"));
            return run;
        }
        finally { _checkGate.Release(); }
    }

    /// <summary>version_save: commits the project on the session's own branch (never main or dev, never a push). Kept (last 50) and written as the event Werkstatt.version.</summary>
    public async Task<VersionInfo> VersionSaveAsync(string? message)
    {
        var v = await BuildTools.Save(Build(), message, clock);
        lock (_gate) { _versions.Add(v); if (_versions.Count > MaxVersions) _versions.RemoveAt(0); Changed(); }
        Emit("Werkstatt.version", $"{v.Hash} {v.Message}");
        return v;
    }


    /// <summary>screenshot: the pictures of the app (375 and 1440 px, light and dark) through the base's picture mode; one run at a time. The last 10 runs are kept and written as the event Werkstatt.shots.</summary>
    public async Task<ShotRun> ShotAsync(IReadOnlyList<ShotPage>? pages, CancellationToken ct)
    {
        var b = Build();
        var run = await _shotTools.Take(id, b.ProjectDir, pages ?? [], ct);
        lock (_gate) { _shots.Add(run); if (_shots.Count > ShotTools.MaxRuns) _shots.RemoveAt(0); Changed(); }
        Emit("Werkstatt.shots", run.Ok ? $"{run.Files.Count} pictures" : "no pictures: " + run.Error!.Split('\n')[0]);
        return run;
    }

    public string RuleLookup(string? ruleId) => Lookups.Rule(Build().ProjectDir, ruleId);
    public string KitLookup(string? part) => Lookups.Kit(Build().ProjectDir, part);
}

/// <summary>The work of every session, made on first use.</summary>
public sealed class WorkRegistry(string stateDir, TimeSpan askTimeout, TimeProvider clock, Func<Guid, BuildContext?>? build = null)
{
    readonly ConcurrentDictionary<Guid, SessionWork> _all = new();
    public SessionWork For(Guid id) => _all.GetOrAdd(id, i => new SessionWork(i, stateDir, askTimeout, clock, build?.Invoke(i)));
}
