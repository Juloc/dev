using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Dev.Runner.Tools;

/// <summary>The newest version of a tool and how to fetch it: the address of the archive and the vendor's digest of it.</summary>
public sealed record Release(string Version, Uri Url, string Algorithm, string DigestHex);

/// <summary>How a tool is installed: unpacked from an archive (strip = leading path parts dropped) or put in by npm from the checked tarball.</summary>
public enum ToolKind { Npm, Archive }

/// <summary>One tool of the registry. <see cref="Name"/> is the only thing that ever becomes a folder name, and it comes from this list, never from a request.</summary>
public sealed record ToolDef(string Name, string Bin, bool AutomaticDefault, ToolKind Kind, int Strip, Func<ToolsConfig, HttpClient, CancellationToken, Task<Release>> Latest);

public static partial class ToolRegistry
{
    [GeneratedRegex(@"^[0-9]{1,6}(\.[0-9]{1,6}){1,3}(-[0-9a-z][0-9a-z.]{0,30})?$")]
    private static partial Regex VersionPattern();

    /// <summary>A version that is safe as a folder name and a link target: digits and dots, an optional lower-case pre-release part; no slash, no "..", no leading dot.</summary>
    public static bool IsVersion(string? v) => v is { Length: <= 48 } && VersionPattern().IsMatch(v) && !v.Contains("..");

    public static string CheckVersion(string? v) => IsVersion(v) ? v! : throw new ToolException("the vendor's version is not a plain version number");

    public static readonly IReadOnlyList<ToolDef> All =
    [
        new("claude-code", "claude", true, ToolKind.Npm, 0, (c, h, ct) => NpmLatest(c, h, "@anthropic-ai/claude-code", ct)),
        new("codex", "codex", true, ToolKind.Npm, 0, (c, h, ct) => NpmLatest(c, h, "@openai/codex", ct)),
        new("node", "node", true, ToolKind.Archive, 1, NodeLatest),
        new("dotnet", "dotnet", false, ToolKind.Archive, 0, DotnetLatest),
        new("gh", "gh", true, ToolKind.Archive, 1, GhLatest),
    ];

    public static ToolDef? Find(string? name) => All.FirstOrDefault(t => t.Name == name);

    static (string Node, string Gh, string Dotnet) Arch() => RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 => ("x64", "amd64", "linux-x64"),
        Architecture.Arm64 => ("arm64", "arm64", "linux-arm64"),
        _ => throw new ToolException("this machine's processor is not supported"),
    };

    static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static JsonElement Parse(string json)
    {
        try { using var doc = JsonDocument.Parse(json); return doc.RootElement.Clone(); }
        catch (JsonException) { throw new ToolException("a version list could not be read"); }
    }

    // ---- npm: the registry's own JSON gives the version, the tarball and its sha512 "integrity" ----
    static async Task<Release> NpmLatest(ToolsConfig cfg, HttpClient http, string package, CancellationToken ct)
    {
        var json = Parse(await ToolArchive.GetText(http, cfg, cfg.NpmRegistry.TrimEnd('/') + "/" + package.Replace("/", "%2f") + "/latest", ct));
        var version = ToolRegistry.CheckVersion(Str(json, "version"));
        var dist = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("dist", out var d) ? d : default;
        var url = ToolArchive.CheckUrl(Str(dist, "tarball"), cfg);
        if (url.Host != new Uri(cfg.NpmRegistry).Host) throw new ToolException("the tarball is not on the registry's host");
        var integrity = Str(dist, "integrity") ?? "";
        if (!integrity.StartsWith("sha512-", StringComparison.Ordinal)) throw new ToolException("the registry gives no sha512 integrity");
        try { return new Release(version, url, "sha512", Convert.ToHexString(Convert.FromBase64String(integrity[7..]))); }
        catch (FormatException) { throw new ToolException("the registry's integrity is not readable"); }
    }

    // ---- Node: dist/index.json, the newest LTS; SHASUMS256.txt beside the archive ----
    static async Task<Release> NodeLatest(ToolsConfig cfg, HttpClient http, CancellationToken ct)
    {
        var (arch, _, _) = Arch();
        var index = Parse(await ToolArchive.GetText(http, cfg, cfg.NodeDist.TrimEnd('/') + "/index.json", ct));
        if (index.ValueKind != JsonValueKind.Array) throw new ToolException("a version list could not be read");
        foreach (var e in index.EnumerateArray())
        {
            if (Str(e, "lts") is not { Length: > 0 } || Str(e, "version") is not { } v || !v.StartsWith('v')) continue;
            if (!e.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array || !files.EnumerateArray().Any(f => f.ValueKind == JsonValueKind.String && f.GetString() == "linux-" + arch)) continue;
            var version = CheckVersion(v[1..]);
            var file = $"node-v{version}-linux-{arch}.tar.gz";
            var dir = cfg.NodeDist.TrimEnd('/') + "/v" + version + "/";
            var sums = await ToolArchive.GetText(http, cfg, dir + "SHASUMS256.txt", ct);
            return new Release(version, ToolArchive.CheckUrl(dir + file, cfg), "sha256", ToolArchive.FromSums(sums, file));
        }
        throw new ToolException("no LTS version of Node found");
    }

    // ---- .NET: the release metadata of the pinned channel, the sdk's file with its sha512 ----
    static async Task<Release> DotnetLatest(ToolsConfig cfg, HttpClient http, CancellationToken ct)
    {
        var (_, _, rid) = Arch();
        var json = Parse(await ToolArchive.GetText(http, cfg, cfg.DotnetMetadata.TrimEnd('/') + "/" + cfg.DotnetChannel + "/releases.json", ct));
        var latest = CheckVersion(Str(json, "latest-sdk"));
        if (json.TryGetProperty("releases", out var releases) && releases.ValueKind == JsonValueKind.Array)
            foreach (var r in releases.EnumerateArray())
            {
                var sdks = new List<JsonElement>();
                if (r.TryGetProperty("sdk", out var one)) sdks.Add(one);
                if (r.TryGetProperty("sdks", out var many) && many.ValueKind == JsonValueKind.Array) sdks.AddRange(many.EnumerateArray());
                foreach (var sdk in sdks.Where(s => Str(s, "version") == latest))
                    if (sdk.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
                        foreach (var f in files.EnumerateArray())
                            if (Str(f, "rid") == rid && Str(f, "name") is { } n && n.EndsWith(".tar.gz", StringComparison.Ordinal) && Str(f, "hash") is { Length: > 0 } hash)
                                return new Release(latest, ToolArchive.CheckUrl(Str(f, "url"), cfg), "sha512", hash);
            }
        throw new ToolException("the release metadata has no linux sdk archive for the newest version");
    }

    // ---- gh: GitHub's latest release of cli/cli; the checksums file is one of its assets ----
    static async Task<Release> GhLatest(ToolsConfig cfg, HttpClient http, CancellationToken ct)
    {
        var (_, arch, _) = Arch();
        var json = Parse(await ToolArchive.GetText(http, cfg, cfg.GithubApi.TrimEnd('/') + "/repos/cli/cli/releases/latest", ct));
        var tag = Str(json, "tag_name") ?? "";
        var version = CheckVersion(tag.StartsWith('v') ? tag[1..] : tag);
        var archive = $"gh_{version}_linux_{arch}.tar.gz";
        var sumsName = $"gh_{version}_checksums.txt";
        string? archiveUrl = null, sumsUrl = null;
        if (json.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            foreach (var a in assets.EnumerateArray())
            {
                if (Str(a, "name") == archive) archiveUrl = Str(a, "browser_download_url");
                if (Str(a, "name") == sumsName) sumsUrl = Str(a, "browser_download_url");
            }
        if (archiveUrl is null || sumsUrl is null) throw new ToolException("the release has no linux archive or checksums file");
        var sums = await ToolArchive.GetText(http, cfg, sumsUrl, ct);
        return new Release(version, ToolArchive.CheckUrl(archiveUrl, cfg), "sha256", ToolArchive.FromSums(sums, archive));
    }
}
