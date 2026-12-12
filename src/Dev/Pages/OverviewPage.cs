using Base.Service;
using Base.Ui;

namespace Dev;

/// <summary>An empty page of step 0: it says what will be here. The content comes with a later step of the plan.</summary>
[Page("/", Permissions.Session)]
public sealed class OverviewPage : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) =>
        page.Title("overview.title").Add(new El(Tag.P, new T("overview.text")));
}
