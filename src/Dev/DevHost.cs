using Base.Accounts;
using Base.Core;
using Base.Data;
using Base.Service;
using Base.Ui;
using Base.Web;
using Base.Web.Settings;
using Dev.DockerApp;
using Dev.Integrations.DockerApp;
using Dev.Integrations.Runner;
using Dev.Runner;
using Dev.Sessions;

namespace Dev;

/// <summary>
/// The app's own part of an app on the base: its definition (id, name, roles with their permissions, migrations) and the four calls of the base. Everything else (the data sources,
/// the accounts, the door, the guard, the headers, the texts and files) is the base's.
/// </summary>
public static class DevHost
{
    public const string AppIdValue = "dev";

    public static MigrationSet Migrations => MigrationSet.FromAssembly(typeof(DevHost).Assembly, "dev");

    /// <summary>The app's definition. The roles and their permissions are the one table of SEC-03; the role "admin" holds every permission and names none.</summary>
    public static BaseAppOptions Options => new(AppIdValue, "Dev", typeof(DevHost).Assembly)
    {
        Migrations = [Migrations],
        Embeddable = true,                // JulOS shows Dev as a window of its desktop (SHELL-04): frame-ancestors only the linked hub, as with Todo and Remote
        Description = new Localized("Owner-only admin app for the development machine: queue, environments, chats and the PC.", "Verwaltungs-App für die Entwicklungsmaschine, nur für den Besitzer: Warteschlange, Umgebungen, Chats und PC."),
        Icon = "sliders",
        AccentHue = 180,                  // the same as --accent-hue in Assets/app.css (COLOR-01); for /api/about and the hub's tile
        // the menu: the five pages of the plan, and the settings at the foot (and in the person menu)
        Places =
        [
            new("/", "nav.overview", "list", Permissions.Session),
            new("/queue", "nav.queue", "list", Permissions.Session),
            new("/environments", "nav.envs", "list", Permissions.Session),
            new("/chats", "nav.chats", "bot", DevPermissions.Runner),
            new("/pc", "nav.pc", "list", Permissions.Session),
            new("/settings", "settings.title", "sliders", Permissions.Session, Foot: true),
            // the link to the runner (OPS-03): an area of the settings, for the administrator
            new("/settings/runner", "runner.set.title", "link", DevPermissions.Runner, SettingsGroup: "settings.group.system", SubKey: "runner.set.sub"),
        ],
        Settings = [.. RunnerSettingRules.All, .. DockerAppSettingRules.All],
        // one administrator: the first account comes from the setup code (or, linked to JulOS through install.json, from the hub sign-in), every other person only by an invitation of an administrator (AUTH-11); there is no self sign-up
        Roles = [new(Roles.Admin, new Localized("Administrator", "Administration"))],
    };

    /// <summary>
    /// Makes the app. The connection string comes from the setting BASE_DB. <paramref name="configure"/> lets a test change the host (for example the test server); <paramref name="options"/> lets it
    /// change the app's definition (a place of the menu that only some roles may open).
    /// </summary>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null, Func<BaseAppOptions, BaseAppOptions>? options = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        configure?.Invoke(builder);
        var definition = options is null ? Options : options(Options);
        builder.AddBase(definition);
        // the link to the werkstatt runner: one named client without redirects, proxy or cookies (the key is never sent to where a redirect leads) and with a guarded connection (no link-local address, RunnerGuard), the finder of address and key, and the client itself
        builder.Services.AddHttpClient(RunnerClient.ClientName).ConfigureHttpClient(h => h.Timeout = RunnerClient.TotalTimeout).ConfigurePrimaryHttpMessageHandler(RunnerGuard.CreateHandler);
        builder.Services.AddSingleton<RunnerLink>();
        builder.Services.AddSingleton<IRunnerClient, RunnerClient>();   // not TryAdd: a test puts a runner in memory after this
        // follows the work of the running sessions and tells the live stream /api/live/work (a long poll from here: the runner keeps no address of the app)
        builder.Services.AddHostedService(sp => new Dev.Work.WorkWatcher(ct => sp.GetRequiredService<RunnerLink>().OpenAsync(ct), sp.GetRequiredService<IRunnerClient>(), sp.GetRequiredService<LiveHub>(), TimeProvider.System));
        // the link to the docker app's install door: the same kind of client (no redirect, proxy or cookies, guarded connection), the finder of address and key (the key comes from the base's connect, scope install)
        builder.Services.AddHttpClient(DockerAppClient.ClientName).ConfigureHttpClient(h => h.Timeout = DockerAppClient.TotalTimeout).ConfigurePrimaryHttpMessageHandler(RunnerGuard.CreateHandler);
        builder.Services.AddSingleton<DockerAppLink>();
        builder.Services.AddSingleton<Dev.Store.StoreInstaller>();
        builder.Services.AddSingleton<IDockerAppClient, DockerAppClient>();   // not TryAdd: a test puts the docker app in memory after this
        var app = builder.Build();
        app.UseBase();
        app.MapBase();
        app.MapLiveStream("/api/live/work", DevPermissions.Runner, caller => Dev.Work.WorkWatcher.Topic);   // only the people with dev.runner read it
        return app;
    }

    /// <summary>Brings the schema up to date, writes the setup code to the log while there is no account, then starts.</summary>
    public static async Task StartAsync(WebApplication app)
    {
        await app.StartBaseAsync();
        await app.StartAsync();
    }
}

public static class DevProgram
{
    public static async Task Main(string[] args)
    {
        // two helpers for scripts/measure.sh, throwaway data only: a person with a real password hash and known one-time codes, and the code of the moment for a made-up secret
        if (args is ["seed-person", var name, var password, var secret, var recoveryPrefix, var count]) { await DevTools.SeedPersonAsync(name, password, secret, recoveryPrefix, int.Parse(count)); return; }
        if (args is ["code", var key]) { Console.WriteLine(DevTools.CodeNow(key)); return; }

        var app = DevHost.Build(args);
        await DevHost.StartAsync(app);
        await app.WaitForShutdownAsync();
    }
}

/// <summary>
/// What scripts/measure.sh needs to sign in for real: a person whose password is hashed by the base's own hasher, a made-up authenticator secret, and many one-time recovery
/// codes (a code of the app works once per 30 seconds, so a measurement of twenty sign-ins could not use it). Never a real person: the values come from the script.
/// </summary>
internal static class DevTools
{
    public static async Task SeedPersonAsync(string name, string password, string secret, string recoveryPrefix, int count)
    {
        var app = DevHost.Build([]);
        await app.StartBaseAsync();
        var users = app.Services.GetRequiredService<UserStore>();
        var hasher = app.Services.GetRequiredService<PasswordHasher>();
        var codes = Enumerable.Range(1, count).Select(i => RecoveryCodes.Hash($"{recoveryPrefix}-{i:0000}"));
        await users.CreateAsync(name, await hasher.HashAsync(password), secret, confirmed: true, codes, [Roles.Admin], replacePending: false);
    }

    public static string CodeNow(string secret) => Totp.Hotp(Base32.Decode(secret), TimeProvider.System.GetUtcNow().ToUnixTimeSeconds() / Totp.StepSeconds);
}
