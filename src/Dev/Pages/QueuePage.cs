using Base.Service;
using Base.Ui;

namespace Dev;

/// <summary>An empty page of step 0: it says what will be here. The content comes with a later step of the plan.</summary>
[Page("/queue", Permissions.Session)]
public sealed class QueuePage : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) =>
        page.Title("queue.title").Add(new El(Tag.P, new T("queue.text")));
}
