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

    /// <summary>Whether a session is live: only the three states the runner names. Anything else (stopped, a state this app does not know) is not live; the state tag and the Stop button both ask this one place.</summary>
    public static bool IsLive(string? state) => state is "running" or "waiting" or "starting";

    /// <summary>A state of the runner as a tag: starting waits, running is fine, waiting means the agent waits for the owner, stopped is quiet.</summary>
    public static void StateCell(ref Html h, string state)
    {
        var tag = state switch { "running" => "ok", "waiting" => "warn", "starting" => "waiting", _ => "hidden" };
        StateTag.Write(ref h, tag, "chats.state." + (IsLive(state) ? state : "stopped"));
    }

    /// <summary>The newest events first, at most <see cref="ShortList"/> of them, or <see cref="LongList"/> when the person asked for all (the runner gives events oldest first).</summary>
    public const int ShortList = 20, LongList = 100;

    public static IReadOnlyList<RunnerEvent> Newest(IReadOnlyList<RunnerEvent> events, bool all) => [.. events.Reverse().Take(all ? LongList : ShortList)];

    public static string Short(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd() + "…";
}

/// <summary>
/// The sessions of the runner as an explorer table: name, project, account, state, last text, started; a click on a row opens the session. The page is only the frame (title, the button) and holds the room of the list, a <see cref="Deferred"/> of fixed height;
/// the runner is asked by <see cref="ChatsListPart"/> after the page has been sent (PERF-01, SHELL-02), so a slow runner never holds the page. Without script the room holds a link to the part (PAGE-01).
/// </summary>
[Page("/chats", DevPermissions.Runner)]
public sealed class ChatsPage : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page)
    {
        page.Title("chats.title").Sub("chats.sub");
        page.Add(new Deferred("/chats/list", 480, 480) { Uses = ["c/Table.js"] });
        page.Add(new ActionBar(null, null, new LinkButton("/chats/new", "chats.new", ButtonKind.Primary) { IconName = Ic.Plus }) { Pill = true, InHeadWide = true });
    }
}

/// <summary>The list of the sessions, after the page. One Execute service ListSessions reads the settings on its own connection (PERF-02: a declared budget). Without settings or with the runner off it shows the empty state with the reason and a link to the settings.</summary>
[Part("/chats/list", DevPermissions.Runner)]
[Budget(Calls = 3, Trips = 3, Kb = 100)]      // PERF-02: the Execute service ListSessions reads the settings on its own connection; the number of calls is one
public sealed class ChatsListPart(ListSessions list) : Part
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

    public override IComponent Define()
    {
        if (_problem is not null) return new Card(null, SessionParts.Off(_problem)) { Flush = true };
        return new Table<RunnerSession>(_sessions, Columns, "chats.empty")
        {
            LabelKey = "chats.title",
            Explorer = true,
            Key = "sessions",
            Empty = new EmptyState(Ic.Bot, "chats.empty", "chats.empty.text", "/chats/new", "chats.new"),
        };
    }
}

/// <summary>
/// "New session": the project and the account as selects from the runner, the first prompt and a name. A wrong input shows the form again with every wrong field named (FORM-02); a good one starts the session and leads to its page. The button of the form is the
/// confirmation (the owner's rule). The two selects come from the runner (one Execute service, two calls to it, PERF-02: a declared budget). This page keeps its runner call inline and is no <see cref="Deferred"/>: the answer of a refused post shows this same
/// form again with what was typed (<see cref="PageResult.Again"/>), and a part fetched afterwards would be a new request that has neither the typed values nor the problem.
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
        return result.Ok ? PageResult.Redirect("/chats/" + result.Value.Id.ToString("D"), "chats.hint.started") : Refused(result.Error!);
    }

    /// <summary>A refusal with wrong fields shows the form again with them named; one without fields (the runner is off, an unknown project) shows the form again with the problem at its top, so the typed prompt stays (FORM-02).</summary>
    private static PageResult Refused(Error error) => error.Fields is { Count: > 0 } ? PageResult.From(error) : PageResult.Again(error);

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
/// One session: the page is the frame (title, back link) and the room of the session, a <see cref="Deferred"/> of fixed height; <see cref="SessionPart"/> asks the runner after the page has been sent. The Stop button posts here (its own button is the confirmation, the owner's rule).
/// </summary>
[Page("/chats/{id:guid}", DevPermissions.Runner, MaxBody = 4096)]
public sealed class SessionPage(StopSession stop) : Page
{
    private Guid _id;
    private bool _all;

    public override ValueTask Load(PageContext c)
    {
        _id = c.RouteGuid("id") ?? Guid.Empty;
        _all = c.Query("all") == "1";
        return ValueTask.CompletedTask;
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
        page.Add(new Deferred("/chats/" + _id.ToString("D") + "/live" + (_all ? "?all=1" : ""), 960, 960) { Uses = ["c/Table.js"] });
    }
}

/// <summary>The facts of one session, the Stop button and its newest events (newest first, 20, with "show more" for up to 100), after the page. The service asks the runner for the session and its events (Execute, a declared budget).</summary>
[Part("/chats/{id:guid}/live", DevPermissions.Runner)]
[Budget(Calls = 3, Trips = 3, Kb = 100)]      // PERF-02: the Execute service ReadSessionEvents reads the settings on its own connection
public sealed class SessionPart(ReadSessionEvents read) : Part
{
    private SessionView? _view;
    private Error? _problem;
    private Guid _id;
    private bool _all;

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
        _all = c.Query("all") == "1";
        var result = await c.Run(read, _id);
        if (result.Ok) { _view = result.Value; return; }
        if (SessionParts.IsRunnerProblem(result.Error!)) { _problem = result.Error; return; }
        c.Fail(result.Error!);
    }

    public override IComponent Define()
    {
        if (_view is null) return new Card(null, SessionParts.Off(_problem ?? RunnerLink.NotSet())) { Flush = true };
        var s = _view.Session;
        var facts = new List<(string, IComponent)>
        {
            ("chats.col.name", new Text(s.Name)),
            ("chats.col.project", new Text(s.Project)),
            ("chats.col.account", new Text(s.Account)),
            ("chats.col.state", new Own((ref Html h) => SessionParts.StateCell(ref h, s.State))),
        };
        if (s.Started is { } at) facts.Add(("chats.col.started", new Own((ref Html h) => h.Moment(at))));
        var parts = new List<IComponent> { new Facts([.. facts]) };
        if (SessionParts.IsLive(s.State))
            parts.Add(new Form("/chats/" + _id.ToString("D"), new El(Tag.Div, new Button("chats.stop", ButtonKind.Danger) { IconName = Ic.X }).Class("form-actions")));
        var shown = SessionParts.Newest(_view.Events, _all);
        var events = new List<IComponent> { new Table<RunnerEvent>(shown, Columns, "chats.events.empty") { LabelKey = "chats.events" } };
        if (!_all && _view.Events.Count > SessionParts.ShortList)
            events.Add(new El(Tag.Div, new LinkButton("/chats/" + _id.ToString("D") + "?all=1", "chats.events.more", ButtonKind.Quiet)).Class("form-actions"));
        return new El(Tag.Div, new Card("chats.facts", [.. parts]), new Card("chats.events", [.. events]) { Flush = true });
    }
}
