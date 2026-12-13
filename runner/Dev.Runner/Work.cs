using System.Collections.Concurrent;
using System.Text.Json;

namespace Dev.Runner;

public sealed record PlanStepInput(string? Id, string? Title);
public sealed record QuestionInput(string? Id, string? Text, List<string>? Choices, string? Recommended);

public sealed record PlanStep(string Id, string Title, string State, string Note);
public sealed record Question(string Id, string Text, IReadOnlyList<string> Choices, string? Recommended, string Mode);
public sealed record OpenQuestion(string Id, string Text, IReadOnlyList<string> Choices, string? Recommended, string Mode, string Asked);
public sealed record LiveLine(string Text, string? Time);
public sealed record WorkView(IReadOnlyList<PlanStep> Plan, LiveLine Live, IReadOnlyList<OpenQuestion> Questions);
public sealed record AnswerItem(string Id, string Answer);
public sealed record AskResult(bool TimedOut, IReadOnlyList<AnswerItem> Answers);
public sealed record AnswerRequest(string? QuestionId, string? Choice, string? Text);

/// <summary>
/// What the agent reported through the tools of one session: the plan, the live line and the open questions. Kept in memory (a restart of the runner starts it empty; the events stay in the event file).
/// All changes go through one lock; <see cref="Ask"/> waits outside it.
/// </summary>
public sealed class SessionWork(Guid id, string stateDir, TimeSpan askTimeout, TimeProvider clock)
{
    public const int MaxOpenQuestions = 20;
    readonly object _gate = new();
    List<PlanStep> _plan = [];
    LiveLine _live = new("", null);
    readonly Dictionary<string, (Batch Batch, Question Q, string Asked)> _open = [];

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
        lock (_gate) _plan = [.. steps];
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
        }
        Emit("Werkstatt.step", $"{stepId} {state}" + (note.Length > 0 ? ": " + note : ""));
        return step;
    }

    public void Progress(string text)
    {
        lock (_gate) _live = new LiveLine(text, clock.GetUtcNow().ToString("O"));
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
        }
        Emit("Werkstatt.ask", questions.Count == 1 ? questions[0].Text : $"{questions.Count} questions");
        var timedOut = false;
        try { await batch.Done.Task.WaitAsync(askTimeout, clock, ct); }
        catch (TimeoutException) { timedOut = true; }
        catch (OperationCanceledException) { timedOut = true; }
        lock (_gate)
        {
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
            if (entry.Batch.Questions.All(q => entry.Batch.Answers.ContainsKey(q.Id))) entry.Batch.Done.TrySetResult();
        }
        Emit("Werkstatt.answer", $"{questionId}: {answer}");
    }

    public WorkView View()
    {
        lock (_gate)
            return new WorkView([.. _plan], _live,
                [.. _open.Values.OrderBy(v => v.Asked, StringComparer.Ordinal).Select(v => new OpenQuestion(v.Q.Id, v.Q.Text, v.Q.Choices, v.Q.Recommended, v.Q.Mode, v.Asked))]);
    }
}

/// <summary>The work of every session, made on first use.</summary>
public sealed class WorkRegistry(string stateDir, TimeSpan askTimeout, TimeProvider clock)
{
    readonly ConcurrentDictionary<Guid, SessionWork> _all = new();
    public SessionWork For(Guid id) => _all.GetOrAdd(id, i => new SessionWork(i, stateDir, askTimeout, clock));
}
