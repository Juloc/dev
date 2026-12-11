using Base.Core;
using Base.Service;
using Base.Ui;
using Base.Web;
using Base.Web.Pages;
using Base.Web.Settings;

namespace Dev;

/// <summary>The settings: the base's appearance card and the person's own switch for the AI. The account, the devices, the people and the installation are pages of the base.</summary>
[Page("/settings", Permissions.Session)]
public sealed class SettingsPage(ReadAiState readAi) : Page
{
    private AiState _ai = new(false, false, 0, 0);
    private Caller _caller = null!;

    public override async ValueTask Load(PageContext c)
    {
        _caller = c.Caller!;
        var ai = await c.Run(readAi, default);
        if (!ai.Ok) { c.Fail(ai.Error!); return; }
        _ai = ai.Value;
    }

    public override void Define(PageBody page)
    {
        page.Title("settings.title").Layout("columns");
        page.Add(AppearanceCard.For(_caller, Form, "/settings"));
        page.Add(new AiCard(Form, _ai, "/settings"));
    }
}
