using Base.Core;
using Base.Service;
using Base.Ui;
using Dev.Integrations.Runner;
using Dev.Runner;

namespace Dev.Sessions;

internal delegate void WriteHtml(ref Html h);

/// <summary>A value written by a function: for a fact whose value is a tag or a time (the base's own part of this kind is internal to it).</summary>
internal sealed class Own(WriteHtml write) : IComponent
{
    public void Write(ref Html h) => write(ref h);
}

/// <summary>What the pages of the sessions share: the empty state when there is no runner to ask, and the words of a state.</summary>
internal static class SessionParts
{
    /// <summary>The errors that mean "no runner to talk to now" (not set, not answering, not accepting the key, an answer that cannot be read): the page shows them as its empty state with a link to the settings, never as a fault.</summary>
    public static bool IsRunnerProblem(Error e) => e.Code is RunnerCodes.NotSet or RunnerCodes.Offline or RunnerCodes.Denied or RunnerCodes.TooLarge or RunnerCodes.BadAnswer;

    public static EmptyState Off(Error problem) => new(Ic.Link, "chats.off.title", "err." + problem.Code, "/settings/runner", "chats.off.settings", Ic.Sliders);

    /// <summary>A state of the runner as a tag: starting waits, running is fine, waiting means the agent waits for the owner, stopped is quiet.</summary>
    public static void StateCell(ref Html h, string state)
    {
        var tag = state switch { "running" => "ok", "waiting" => "warn", "starting" => "waiting", _ => "hidden" };
        StateTag.Write(ref h, tag, "chats.state." + (state is "running" or "waiting" or "starting" ? state : "stopped"));
    }

    public static string Short(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd() + "…";
}

/// <summary>
/// The sessions of the runner as an explorer table: name, project, account, state, last text, started; a click on a row opens the session. The sessions are in the runner, so the one service is an Execute service that reads the address and key on its own connection (PERF-02:
/// the page declares a budget and says why). Without settings or with the runner off the page shows the empty state with the reason and a link to the settings (the walkthrough runs without a runner).
/// </summary>
[Page("/chats", DevPermissions.Runner)]
[Budget(Calls = 3, Trips = 3, Kb = 100)]      // PERF-02: the Execute service ListSessions reads the settings on its own connection; the number of calls is one
public sealed class ChatsPage(ListSessions list) : Page
{
    private IReadOnlyList<RunnerSession> _sessions = [];
    private Error? _problem;

    private static readonly Column<RunnerSession>[] Columns =
    [
        new("chats.col.name", static (ref Html h, RunnerSession r) => h.Text(r.Name)) { Link = static (ref Html h, RunnerSession r) => h.SetUrl(Attr.Href, "/chats/", r.Id) },
        new("chats.col.project", static (ref Html h, RunnerSession r) => h.Text(r.Project)) { From = ColumnFrom.M },
        new("chats.col.account", static (ref Html h, RunnerSession r) => h.Text(r.Account)) { From = ColumnFrom.L },
        new("chats.col.state", static (ref Html h, RunnerSession r) => SessionParts.StateCell(ref h, r.State)) { State = true },
        new("chats.col.last", static (ref Html h, RunnerSession r) => h.Text(SessionParts.Short(r.LastText, 120))) { From = ColumnFrom.L, PhoneHide = true },
        new("chats.col.started", static (ref Html h, RunnerSession r) => { if (r.Started is { } at) h.Moment(at); }) { From = ColumnFrom.M, PhoneHide = true },
    ];

    public override async ValueTask Load(PageContext c)
    {
        var result = await c.Run(list, default);
        if (result.Ok) { _sessions = result.Value.Sessions; return; }
        if (SessionParts.IsRunnerProblem(result.Error!)) { _problem = result.Error; return; }
        c.Fail(result.Error!);
    }

    public override void Define(PageBody page)
    {
        page.Title("chats.title").Sub("chats.sub");
        if (_problem is not null) { page.Add(new Card(null, SessionParts.Off(_problem)) { Flush = true }); return; }
        page.Add(new Table<RunnerSession>(_sessions, Columns, "chats.empty")
        {
            LabelKey = "chats.title",
            Explorer = true,
            Key = "sessions",
            Empty = new EmptyState(Ic.Bot, "chats.empty", "chats.empty.text", "/chats/new", "chats.new"),
        });
        page.Add(new ActionBar(null, null, new LinkButton("/chats/new", "chats.new", ButtonKind.Primary) { IconName = Ic.Plus }) { Pill = true, InHeadWide = true });
    }
}

/// <summary>
/// "New session": the project and the account as selects from the runner, the first prompt and a name. A wrong input shows the form again with every wrong field named (FORM-02); a good one starts the session and leads to its page. The button of the form is the
/// confirmation (the owner's rule). The two selects come from the runner (one Execute service, two calls to it, PERF-02: a declared budget).
/// </summary>
[Page("/chats/new", DevPermissions.Runner, MaxBody = 16384)]
[Budget(Calls = 3, Trips = 3, Kb = 100)]      // PERF-02: the Execute services read the settings on their own connection
public sealed class NewSessionPage(ReadRunnerChoices choices, StartSession start) : Page
{
    private RunnerChoices _choices = new([], []);
    private Error? _problem;

    public override async ValueTask Load(PageContext c)
    {
        var result = await c.Run(choices, default);
        if (result.Ok) { _choices = result.Value; return; }
        if (SessionParts.IsRunnerProblem(result.Error!)) { _problem = result.Error; return; }
        c.Fail(result.Error!);
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(start, new NewSession(form.Get("project"), form.Get("account"), form.Get("prompt"), form.Get("name")));
        return result.Ok ? PageResult.Redirect("/chats/" + result.Value.Id.ToString("D"), "chats.hint.started") : PageResult.From(result.Error!);
    }

    private static Choice[] Of(IReadOnlyList<string> names) => [.. names.Select(n => new Choice(n, "", Text: n))];

    public override void Define(PageBody page)
    {
        page.Title("chats.new");
        if (_problem is not null) { page.AddDialog(new DialogCard("chats.new", "/chats", [SessionParts.Off(_problem)], [], [new LinkButton("/chats", "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }])); return; }
        const string id = "new-session-form";
        page.AddDialog(new DialogCard("chats.new", "/chats",
            [new ProblemNotice(Form.Problem),
             new Form("/chats/new",
                new FormSelect("project", "chats.field.project", Form, Of(_choices.Projects)),
                new FormSelect("account", "chats.field.account", Form, Of(_choices.Accounts)),
                new FormControl("prompt", "chats.field.prompt", Form, ControlKind.Multiline, maxLength: NewSession.MaxPrompt).Hint("chats.field.prompt_hint"),
                new FormControl("name", "chats.field.name", Form, maxLength: NewSession.MaxName).Hint("chats.field.name_hint").Hints("off")) { Id = id }],
            [], [new LinkButton("/chats", "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }, new Button("chats.start", ButtonKind.Primary) { FormId = id, IconName = Ic.Bolt }]));
    }
}

/// <summary>
/// One session: its facts, a Stop button (its own button is the confirmation, the owner's rule) and the newest events, the newest last (event, tool, short text, time). The service asks the runner for the session and its events (Execute, a declared budget).
/// </summary>
[Page("/chats/{id:guid}", DevPermissions.Runner, MaxBody = 4096)]
[Budget(Calls = 3, Trips = 3, Kb = 100)]      // PERF-02: the Execute service ReadSessionEvents reads the settings on its own connection
public sealed class SessionPage(ReadSessionEvents read, StopSession stop) : Page
{
    private SessionView? _view;
    private Error? _problem;
    private Guid _id;

    private static readonly Column<RunnerEvent>[] Columns =
    [
        new("chats.ev.event", static (ref Html h, RunnerEvent e) => h.Text(e.Event)),
        new("chats.ev.tool", static (ref Html h, RunnerEvent e) => h.Text(e.Tool ?? "")) { From = ColumnFrom.M },
        new("chats.ev.text", static (ref Html h, RunnerEvent e) => h.Text(SessionParts.Short(e.Text, 300))) { Wrap = true },
        new("chats.ev.time", static (ref Html h, RunnerEvent e) => { if (e.Time is { } at) h.Moment(at); }) { From = ColumnFrom.M, PhoneHide = true },
    ];

    public override async ValueTask Load(PageContext c)
    {
        _id = c.RouteGuid("id") ?? Guid.Empty;
        var result = await c.Run(read, _id);
        if (result.Ok) { _view = result.Value; return; }
        if (SessionParts.IsRunnerProblem(result.Error!)) { _problem = result.Error; return; }
        c.Fail(result.Error!);
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        _id = c.RouteGuid("id") ?? Guid.Empty;
        var result = await c.Run(stop, _id);
        return result.Ok ? PageResult.Redirect("/chats/" + _id.ToString("D"), "chats.hint.stopped") : PageResult.From(result.Error!);
    }

    public override void Define(PageBody page)
    {
        page.Title("chats.session").Back("/chats").Layout("stack");
        if (_view is null) { page.Add(new Card(null, SessionParts.Off(_problem ?? RunnerLink.NotSet())) { Flush = true }); return; }
        var s = _view.Session;
        var facts = new List<(string, IComponent)>
        {
            ("chats.col.name", new Text(s.Name)),
            ("chats.col.project", new Text(s.Project)),
            ("chats.col.account", new Text(s.Account)),
            ("chats.col.state", new Own((ref Html h) => SessionParts.StateCell(ref h, s.State))),
        };
        if (s.Started is { } at) facts.Add(("chats.col.started", new Own((ref Html h) => h.Moment(at))));
        var parts = new List<IComponent> { new ProblemNotice(Form.Problem), new Facts([.. facts]) };
        if (s.State != "stopped")
            parts.Add(new Form("/chats/" + _id.ToString("D"), new El(Tag.Div, new Button("chats.stop", ButtonKind.Danger) { IconName = Ic.X }).Class("form-actions")));
        page.Add(new Card("chats.facts", [.. parts]));
        page.Add(new Card("chats.events", new Table<RunnerEvent>(_view.Events, Columns, "chats.events.empty") { LabelKey = "chats.events" }) { Flush = true });
    }
}
