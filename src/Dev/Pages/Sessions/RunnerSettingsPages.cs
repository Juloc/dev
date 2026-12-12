using Base.Core;
using Base.Service;
using Base.Ui;
using Base.Web;
using Dev.Runner;

namespace Dev.Sessions;

/// <summary>
/// The link to the runner (OPS-03): its address, and the key. The address is a setting with a rule on the server (http or https with a host, nothing else) and is saved by its own service with a step-up; the key is made by the app on its own page and is never shown here, only whether one is set. Every wrong field is
/// named at once (FORM-02). One Execute service reads the state on its own connection, so the page declares a budget (PERF-02).
/// </summary>
[Page("/settings/runner", DevPermissions.Runner, MaxBody = 4096, KeepOnStepUp = ["url"])]
[Budget(Calls = 3, Trips = 3, Kb = 100)]      // PERF-02: the Execute service ReadRunnerState reads the settings on its own connection
public sealed class RunnerSettingsPage(SetRunnerUrl setUrl, ReadRunnerState state) : Page
{
    private const string FormId = "runner-url-form";
    private RunnerState _state = new(null, false);

    public override async ValueTask Load(PageContext c)
    {
        var s = await c.Run(state, default);
        if (!s.Ok) { c.Fail(s.Error!); return; }
        _state = s.Value;
    }

    /// <summary>The address decides where the key goes, so saving it needs a step-up like making the key (AUTH-15); the button is the confirmation.</summary>
    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(setUrl, new RunnerUrlInput(form.Get("url")));
        return result.Ok ? PageResult.Redirect("/settings/runner", "settings.saved") : PageResult.From(result.Error!);
    }

    public override void Define(PageBody page)
    {
        page.Title("runner.set.title").Sub("runner.set.sub").Back("/settings").Layout("narrow stack");
        page.Add(new Card("runner.set.address",
            new ProblemNotice(Form.Problem),
            new Form("/settings/runner",
                new FormControl("url", "runner.set.url", Form, maxLength: 200, start: _state.Url ?? "").Hint("runner.set.url_hint").Hints("off"),
                new El(Tag.Div, new Button("common.save", ButtonKind.Primary) { FormId = FormId, IconName = Ic.Check }).Class("form-actions")) { Id = FormId, Confirms = SetRunnerUrl.Purpose }));
        page.Add(new Card("runner.key.title",
            new El(Tag.P, new T(_state.HasKey ? "runner.key.set" : "runner.key.unset")),
            new El(Tag.P, new T("runner.key.about")).Class("field-hint"),
            new El(Tag.Div, new LinkButton("/settings/runner/key", "runner.key.make", ButtonKind.Tonal) { IconName = Ic.Key }).Class("form-actions")));
    }
}

/// <summary>
/// Makes a new runner key. A dangerous step (AUTH-15, the base's one press of its own button): the form that posts to the service names the purpose, so the button is the confirmation and the person presses once. The answer to the post is the page that shows the key ONCE
/// together with its SHA-256 in hex (the value of the runner's <c>RUNNER_KEY_SHA256</c>): never the answer to a visit and never after a redirect, so nothing keeps it.
/// </summary>
[Page("/settings/runner/key", DevPermissions.Runner, MaxBody = 4096)]
[Budget(Calls = 3, Trips = 3, Kb = 100)]      // PERF-02: the Execute service MakeRunnerKey writes through the settings store's own connection
public sealed class RunnerKeyPage(MakeRunnerKey make) : Page
{
    private RunnerKeyMade? _made;

    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(make, default);
        if (!result.Ok) return PageResult.Again(result.Error!);
        _made = result.Value;
        return PageResult.Render();
    }

    public override void Define(PageBody page)
    {
        page.Title("runner.key.make");
        if (_made is { } made)
        {
            page.AddDialog(new DialogCard("runner.key.made", "/settings/runner",
                [new Notice("warn", new T("runner.key.once")),
                 new El(Tag.P, new T("runner.key.old_gone")),
                 new El(Tag.P, new T("runner.key.label_key")).Class("field-hint"),
                 new El(Tag.Div, new CopyText(made.Key, "runner.key.copy")).Class("line"),
                 new El(Tag.P, new T("runner.key.label_sha")).Class("field-hint"),
                 new El(Tag.Div, new CopyText(made.Sha256, "runner.key.copy")).Class("line"),
                 new El(Tag.P, new T("runner.key.next")).Class("field-hint")],
                [], [new LinkButton("/settings/runner", "runner.key.done", ButtonKind.Primary) { IconName = Ic.Check }]));
            return;
        }
        const string id = "runner-key-form";
        page.AddDialog(new DialogCard("runner.key.make", "/settings/runner",
            [new ProblemNotice(Form.Problem),
             new Notice("warn", new T("runner.key.warn")),
             new Form("/settings/runner/key") { Id = id, Confirms = MakeRunnerKey.Purpose }],
            [], [new LinkButton("/settings/runner", "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }, new Button("runner.key.make", ButtonKind.Danger) { FormId = id, IconName = Ic.Key }]));
    }
}
