using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Dev.Integrations.DockerApp;

/// <summary>The calls Dev makes to the docker app's install door (<c>/api/install/v1</c>, docker-app docs/INSTALL-CONTRACT.md). One interface so a test can put the docker app in memory.</summary>
public interface IDockerAppClient
{
    Task<DockerAppReply<IReadOnlyList<StoreApp>>> AppsAsync(DockerAppAccess access, CancellationToken ct);
    Task<DockerAppReply<string>> StartInstallAsync(DockerAppAccess access, string app, string? host, bool replace, CancellationToken ct);
    Task<DockerAppReply<string>> StartUninstallAsync(DockerAppAccess access, string app, CancellationToken ct);
    Task<DockerAppReply<InstallJob>> JobAsync(DockerAppAccess access, string id, CancellationToken ct);
}

/// <summary>
/// The client of the docker app's install door. Every call carries <c>Authorization: Bearer &lt;key&gt;</c> to the address of the connection and nowhere else (the key never goes into a log, an exception or an error text); a call has a time
/// limit (5 s), an answer is read only up to 256 KiB, redirects are not followed, and nothing is thrown for the network, a status or a body: the answer is a <see cref="DockerAppReply{T}"/> with a stable code (CODE-04). App and job ids are checked before any call.
/// </summary>
public sealed partial class DockerAppClient(IHttpClientFactory factory) : IDockerAppClient
{
    public const string ClientName = "dockerapp";
    public const int MaxAnswerBytes = OutboundHttp.MaxAnswerBytes;
    public static readonly TimeSpan Timeout = OutboundHttp.Timeout;
    public static readonly TimeSpan TotalTimeout = OutboundHttp.TotalTimeout;
    private static readonly OutboundCodes Codes = new(DockerAppCodes.NotConnected, DockerAppCodes.Offline, DockerAppCodes.TooLarge, DockerAppCodes.BadAnswer);
    private const string Door = "/api/install/v1";

    [GeneratedRegex("^[a-z0-9-]{1,40}$")] private static partial Regex AppIdRule();
    [GeneratedRegex("^[A-Za-z0-9-]{1,64}$")] private static partial Regex JobIdRule();
    [GeneratedRegex("^[a-z0-9]([a-z0-9.-]{0,251}[a-z0-9])?$")] private static partial Regex HostRule();
    [GeneratedRegex("^[a-z0-9_.-]{1,40}$")] private static partial Regex CodeText();

    public static bool AppIdOk(string? id) => id is not null && AppIdRule().IsMatch(id);
    public static bool JobIdOk(string? id) => id is not null && JobIdRule().IsMatch(id);
    public static bool HostOk(string? host) => host is not null && host.Length <= 253 && HostRule().IsMatch(host);

    public async Task<DockerAppReply<IReadOnlyList<StoreApp>>> AppsAsync(DockerAppAccess access, CancellationToken ct)
    {
        var (fail, node) = await SendAsync(access, HttpMethod.Get, "/apps", null, ct);
        if (fail is not null) return fail.To<IReadOnlyList<StoreApp>>();
        if (node.Field("apps") is not JsonArray array) return DockerAppReply<IReadOnlyList<StoreApp>>.Fail(DockerAppCodes.BadAnswer);
        var list = new List<StoreApp>();
        foreach (var a in array)
            if (a.Field("id").Str() is { } id && AppIdOk(id))
                list.Add(new StoreApp(id, a.Field("label").Str() ?? id, a.Field("version").Str() ?? "", a.Field("installed").Flag(), a.Field("blocked").Str() is { } b && CodeText().IsMatch(b) ? b : null, a.Field("system").Flag()));
        return DockerAppReply<IReadOnlyList<StoreApp>>.Of(list);
    }

    public async Task<DockerAppReply<string>> StartInstallAsync(DockerAppAccess access, string app, string? host, bool replace, CancellationToken ct)
    {
        if (!AppIdOk(app) || (host is not null && !HostOk(host))) return DockerAppReply<string>.Fail(DockerAppCodes.BadInput);
        var body = new JsonObject { ["app"] = app, ["replace"] = replace };
        if (host is not null) body["host"] = host;
        return await StartAsync(access, "/installs", body, ct);
    }

    public async Task<DockerAppReply<string>> StartUninstallAsync(DockerAppAccess access, string app, CancellationToken ct)
    {
        if (!AppIdOk(app)) return DockerAppReply<string>.Fail(DockerAppCodes.BadInput);
        return await StartAsync(access, "/uninstalls", new JsonObject { ["app"] = app }, ct);
    }

    private async Task<DockerAppReply<string>> StartAsync(DockerAppAccess access, string path, JsonObject body, CancellationToken ct)
    {
        var (fail, node) = await SendAsync(access, HttpMethod.Post, path, body.ToJsonString(), ct);
        if (fail is not null) return fail.To<string>();
        return node.Field("id").Str() is { } id && JobIdOk(id) ? DockerAppReply<string>.Of(id) : DockerAppReply<string>.Fail(DockerAppCodes.BadAnswer);
    }

    public async Task<DockerAppReply<InstallJob>> JobAsync(DockerAppAccess access, string id, CancellationToken ct)
    {
        if (!JobIdOk(id)) return DockerAppReply<InstallJob>.Fail(DockerAppCodes.BadInput);
        var (fail, node) = await SendAsync(access, HttpMethod.Get, "/installs/" + id, null, ct);
        if (fail is not null) return fail.To<InstallJob>();
        if (node is null || node.Field("id").Str() is not { } jid || !JobIdOk(jid) || node.Field("steps") is not JsonArray steps) return DockerAppReply<InstallJob>.Fail(DockerAppCodes.BadAnswer);
        var list = steps.Select(x => x.Field("key").Str() is { } k ? new JobStep(k, x.Field("state").Str() ?? "", x.Field("detail").Str()) : null).OfType<JobStep>().ToList();
        JobQuestion? question = null;
        if (node.Field("question") is JsonObject q)
        {
            var href = SameOrigin(access.BaseUrl, q.Field("answerHref").Str() ?? node.Field("answerHref").Str());
            if (href is null || q.Field("key").Str() is not { } qk) return DockerAppReply<InstallJob>.Fail(DockerAppCodes.BadAnswer);     // an address on another origin is refused, never passed on
            question = new JobQuestion(qk, href);
        }
        return DockerAppReply<InstallJob>.Of(new InstallJob(jid, node.Field("kind").Str() ?? "", node.Field("app").Str() ?? "", list, node.Field("outcome").Str(), AddressOf(node.Field("address").Str()), question));
    }

    /// <summary>The address of an installed app, kept only as an https origin or a plain http one on this machine (loopback); anything else is dropped (it is shown and linked to).</summary>
    public static string? AddressOf(string? address)
    {
        if (string.IsNullOrEmpty(address) || address.Length > 512 || address.Any(c => c <= ' ' || c > '~' || c == '\\')) return null;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var u) || u.UserInfo.Length != 0 || u.PathAndQuery != "/" || !string.IsNullOrEmpty(u.Fragment) || address.EndsWith('#')) return null;
        var ok = u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback);
        return ok ? u.GetLeftPart(UriPartial.Authority) : null;
    }

    /// <summary>The address as an absolute URL on the origin of <paramref name="baseUrl"/>: a path of the door (starting with one slash) is put onto it, an absolute address must have exactly that origin. Anything else gives null.</summary>
    public static string? SameOrigin(string baseUrl, string? href)
    {
        if (string.IsNullOrEmpty(href) || href.Length > 512 || href.Any(c => c <= ' ' || c > '~' || c == '\\')) return null;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var b)) return null;
        var origin = b.GetLeftPart(UriPartial.Authority);
        if (href.StartsWith('/')) return href.StartsWith("//") ? null : origin + href;
        return Uri.TryCreate(href, UriKind.Absolute, out var u) && u.UserInfo.Length == 0 && string.Equals(u.GetLeftPart(UriPartial.Authority), origin, StringComparison.OrdinalIgnoreCase) && u.Scheme == b.Scheme ? u.ToString() : null;
    }

    private Task<(Failure? Fail, JsonObject? Body)> SendAsync(DockerAppAccess access, HttpMethod method, string path, string? json, CancellationToken ct) =>
        OutboundHttp.JsonAsync(factory, ClientName, Codes, access.BaseUrl, access.Key, method, Door + path, json, Map, ct);

    /// <summary>What a status and a refusal code of the door mean here. The door's message is never passed on; its code is kept in the detail for the log only. Base's flat shape <c>{"error":"code"}</c> and the nested one are both read.</summary>
    internal static Failure Map(int status, JsonNode? body)
    {
        var detail = OutboundHttp.ErrorCode(body);
        if (status is 401 or 403) return new Failure(DockerAppCodes.Denied, detail);
        if (status >= 500) return new Failure(DockerAppCodes.Offline, detail);
        return detail switch
        {
            "not_found" => new Failure(DockerAppCodes.NotFound, detail),
            "exists" => new Failure(DockerAppCodes.Exists, detail),
            "not_installed" => new Failure(DockerAppCodes.NotInstalled, detail),
            "protected" => new Failure(DockerAppCodes.Protected, detail),
            "system_app" => new Failure(DockerAppCodes.SystemApp, detail),
            "no_version" => new Failure(DockerAppCodes.NoVersion, detail),
            "invalid" => new Failure(DockerAppCodes.Invalid, detail),
            "invalid_link" => new Failure(DockerAppCodes.InvalidLink, detail),
            "no_backup_dir" => new Failure(DockerAppCodes.NoBackupDir, detail),
            "install_busy" => new Failure(DockerAppCodes.InstallBusy, detail),
            "db_not_configured" => new Failure(DockerAppCodes.DbNotConfigured, detail),
            "catalog_unavailable" => new Failure(DockerAppCodes.CatalogUnavailable, detail),
            _ => new Failure(DockerAppCodes.Refused, detail),
        };
    }

    internal static bool HeaderValueOk(string value) => OutboundHttp.HeaderValueOk(value);
}

/// <summary>Types a shared failure as a reply of the docker app client.</summary>
internal static class DockerAppFailureExtensions
{
    public static DockerAppReply<T> To<T>(this Failure f) => DockerAppReply<T>.Fail(f.Code, f.Detail);
}
