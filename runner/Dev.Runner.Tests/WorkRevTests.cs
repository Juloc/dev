using Dev.Runner;

namespace Dev.Runner.Tests;

/// <summary>The revision of the work view and the long wait for a change (GET /work?after=&amp;wait=): at once above `after`, else on a change, else after the time, ended by the caller's token.</summary>
public sealed class WorkRevTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("workrev-").FullName;
    SessionWork Make() => new(Guid.NewGuid(), _dir, TimeSpan.FromSeconds(5), TimeProvider.System);
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Every_change_raises_the_revision_by_one()
    {
        var w = Make();
        Assert.Equal(0, w.View().Rev);
        w.SetPlan([new PlanStep("a", "A", "waiting", "")]);
        Assert.Equal(1, w.View().Rev);
        w.UpdateStep("a", "running", "");
        w.Progress("go");
        Assert.Equal(3, w.View().Rev);
        Assert.Equal(3, w.View().Rev);   // reading changes nothing
    }

    [Fact]
    public async Task Answers_at_once_when_the_revision_is_above_after()
    {
        var w = Make();
        w.Progress("x");
        var view = await w.WaitView(0, TimeSpan.FromSeconds(30), default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, view.Rev);
    }

    [Fact]
    public async Task Waits_and_answers_on_a_change()
    {
        var w = Make();
        var wait = w.WaitView(0, TimeSpan.FromSeconds(30), default);
        await Task.Delay(100);
        Assert.False(wait.IsCompleted);
        w.Progress("now");
        var view = await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, view.Rev);
        Assert.Equal("now", view.Live.Text);
    }

    [Fact]
    public async Task Answers_after_the_time_without_a_change()
    {
        var w = Make();
        var view = await w.WaitView(0, TimeSpan.FromMilliseconds(150), default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, view.Rev);
    }

    [Fact]
    public async Task Ends_when_the_caller_goes_away()
    {
        var w = Make();
        using var cts = new CancellationTokenSource();
        var wait = w.WaitView(0, TimeSpan.FromSeconds(30), cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_question_and_its_answer_are_changes()
    {
        var w = Make();
        var ask = w.Ask([new Question("q1", "Which?", ["a", "b"], null, "plain")], default);
        Assert.Equal(1, w.View().Rev);
        w.Answer("q1", "a", null);
        await ask;
        Assert.Equal(2, w.View().Rev);
    }
}
