using System.Net;
using System.Text.Json;
using Base.Web.Settings;
using Dev.Integrations.Runner;

namespace Dev.DockerApp;

/// <summary>The one setting of the link to the docker app's install door: its base address (<c>dockerapp.url</c>). The key is not a setting: it comes from the base's connect (scope <c>install</c>).</summary>
public static class DockerAppSettingRules
{
    public const string Url = "dockerapp.url";

    public static IReadOnlyList<SettingRule> All { get; } = [new(Url, SettingScope.Instance, NormalizeUrlSetting)];

    /// <summary>
    /// The address as <c>scheme://host[:port]</c>, or null: https for any name, http only on this machine (loopback), ASCII only, no user, path, query or fragment, no trailing dot, and no address the
    /// runner's guard refuses (link-local, where cloud metadata lives, "any", multicast). The same guard also checks the address the socket connects to (<see cref="RunnerGuard"/>).
    /// </summary>
    public static string? NormalizeUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200 || text.Any(c => char.IsControl(c) || c > '~')) return null;
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host) || uri.Host.EndsWith('.') || uri.UserInfo.Length > 0) return null;
        if (uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0) return null;
        if (uri.Scheme == "http" && !IsLoopback(uri)) return null;
        if (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && !RunnerGuard.Allowed(ip)) return null;
        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static bool IsLoopback(Uri uri) =>
        uri.IsLoopback && (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(uri.Host.Trim('[', ']'), out _));

    /// <summary>Empty stays empty (no docker app); anything else must pass <see cref="NormalizeUrl"/>.</summary>
    public static string? NormalizeUrlSetting(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString()?.Trim();
        if (string.IsNullOrEmpty(text)) return "\"\"";
        return NormalizeUrl(text) is { } url ? JsonSerializer.Serialize(url) : null;
    }
}
