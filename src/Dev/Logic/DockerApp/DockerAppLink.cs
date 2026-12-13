using Base.Accounts;
using Base.Core;
using Base.Web.Settings;
using Dev.Integrations.DockerApp;
using Dev.Runner;

namespace Dev.DockerApp;

/// <summary>
/// Finds what a call to the docker app needs: the address (the setting <c>dockerapp.url</c>) and the key, which the base's connect (CONTRACT-03) gave this app for that address with the scope <see cref="Scope"/>.
/// No connection, an address that fails the check, or a key without the scope all give <c>dockerapp_not_connected</c>. Nothing here makes a network call; the key goes only to the connection's own address.
/// </summary>
public sealed class DockerAppLink(SettingsStore store, AppConnections connections)
{
    public const string Scope = "install";

    public async ValueTask<Result<DockerAppAccess>> OpenAsync(CancellationToken ct)
    {
        var stored = await store.GetInstanceAsync(ct);
        var url = RunnerSettingRules.TextOf(stored, DockerAppSettingRules.Url);
        var origin = DockerAppSettingRules.NormalizeUrl(url);
        if (origin is null) return NotConnected();
        return Resolve(origin, await connections.GetAsync(origin, ct));
    }

    /// <summary>The pure part: the connection (null: none) must carry the scope and its address must pass the same check as the setting.</summary>
    public static Result<DockerAppAccess> Resolve(string? url, AppConnection? link)
    {
        if (url is null || link is null || !link.Scopes.Contains(Scope, StringComparer.Ordinal)) return NotConnected();
        var call = link.Base.TrimEnd('/');
        var origin = DockerAppSettingRules.NormalizeUrl(call);
        return origin is null || string.IsNullOrEmpty(link.Key) ? NotConnected() : new DockerAppAccess(origin, link.Key);
    }

    public static Error NotConnected() => new(ErrorKind.Unavailable, DockerAppCodes.NotConnected, "This app is not connected to the docker app with the right to install.");
}
