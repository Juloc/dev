using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Base.Web.Settings;

namespace Dev.Runner;

/// <summary>
/// The two settings of the link to the werkstatt runner (OPS-03, decision in docs/DECISIONS.md): where the runner is (an http or https address on the internal network) and the runner key. The key is NOT typed: the app makes it
/// (<see cref="RunnerKeys.Make"/>), keeps it sealed by the base's secret box and shows it once; the setting holds only the sealed text, which opens only here and only for this purpose.
/// </summary>
public static class RunnerSettingRules
{
    public const string Url = "runner.url", Key = "runner.key";

    public static IReadOnlyList<SettingRule> All { get; } =
    [
        new(Url, SettingScope.Instance, NormalizeUrlSetting),
        new(Key, SettingScope.Instance, NormalizeKeySetting),
    ];

    /// <summary>The field of the settings card (the key has none: it is made on its own page).</summary>
    public static IReadOnlyList<SettingField> Fields { get; } = [SettingField.Text(Url, "runner.set.url", 200, "", "runner.set.url_hint")];

    /// <summary>The address as <c>scheme://host[:port]</c>, or null when it is no http(s) address with a host (no user, no path, query or fragment). The default port is dropped.</summary>
    public static string? NormalizeUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 200 || text.Any(char.IsControl)) return null;
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length > 0) return null;
        if (uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0) return null;
        return uri.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>Empty stays empty (no runner); anything else must pass <see cref="NormalizeUrl"/>.</summary>
    public static string? NormalizeUrlSetting(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString()?.Trim();
        if (string.IsNullOrEmpty(text)) return "\"\"";
        return NormalizeUrl(text) is { } url ? JsonSerializer.Serialize(url) : null;
    }

    /// <summary>The sealed key: base64 of a sealed box (at least nonce and tag, at most 300 bytes), or empty for no key.</summary>
    public static string? NormalizeKeySetting(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString()?.Trim() ?? "";
        if (text.Length == 0) return "\"\"";
        if (text.Length > 400) return null;
        try { var bytes = Convert.FromBase64String(text); if (bytes.Length is < 28 or > 300) return null; }
        catch (FormatException) { return null; }
        return JsonSerializer.Serialize(text);
    }

    /// <summary>The text in a stored value (the JSON text of the setting), or null.</summary>
    public static string? TextOf(IReadOnlyDictionary<string, string> stored, string key)
    {
        if (!stored.TryGetValue(key, out var json)) return null;
        try { return JsonSerializer.Deserialize<string>(json) is { Length: > 0 } s ? s : null; }
        catch (JsonException) { return null; }
    }
}

/// <summary>Making the runner key: 32 random bytes (the system's random numbers), base64url without padding, and its SHA-256 in hex, which is what the runner keeps (<c>RUNNER_KEY_SHA256</c>). Nothing of cryptography is written here (C-13).</summary>
public static class RunnerKeys
{
    public static string Make() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Sha256Hex(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
}
