using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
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
    public const int MaxAnswerBytes = 256 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(8);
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
        if (node?["apps"] is not JsonArray array) return DockerAppReply<IReadOnlyList<StoreApp>>.Fail(DockerAppCodes.BadAnswer);
        var list = new List<StoreApp>();
        foreach (var a in array)
            if (a is not null && Text(a["id"]) is { } id && AppIdOk(id))
                list.Add(new StoreApp(id, Text(a["label"]) ?? id, Text(a["version"]) ?? "", Flag(a["installed"]), Text(a["blocked"]) is { } b && CodeText().IsMatch(b) ? b : null));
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
        return Text(node?["id"]) is { } id && JobIdOk(id) ? DockerAppReply<string>.Of(id) : DockerAppReply<string>.Fail(DockerAppCodes.BadAnswer);
    }

    public async Task<DockerAppReply<InstallJob>> JobAsync(DockerAppAccess access, string id, CancellationToken ct)
    {
        if (!JobIdOk(id)) return DockerAppReply<InstallJob>.Fail(DockerAppCodes.BadInput);
        var (fail, node) = await SendAsync(access, HttpMethod.Get, "/installs/" + id, null, ct);
        if (fail is not null) return fail.To<InstallJob>();
        if (node is null || Text(node["id"]) is not { } jid || !JobIdOk(jid) || node["steps"] is not JsonArray steps) return DockerAppReply<InstallJob>.Fail(DockerAppCodes.BadAnswer);
        var list = steps.Select(s => s is not null && Text(s["key"]) is { } k ? new JobStep(k, Text(s["state"]) ?? "", Text(s["detail"])) : null).OfType<JobStep>().ToList();
        JobQuestion? question = null;
        if (node["question"] is JsonObject q)
        {
            var href = SameOrigin(access.BaseUrl, Text(q["answerHref"]) ?? Text(node["answerHref"]));
            if (href is null || Text(q["key"]) is not { } qk) return DockerAppReply<InstallJob>.Fail(DockerAppCodes.BadAnswer);     // an address on another origin is refused, never passed on
            question = new JobQuestion(qk, href);
        }
        return DockerAppReply<InstallJob>.Of(new InstallJob(jid, Text(node["kind"]) ?? "", Text(node["app"]) ?? "", list, Text(node["outcome"]), Text(node["address"]), question));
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

    private static bool Flag(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    internal sealed record Failed(string Code, string? Detail)
    {
        public DockerAppReply<T> To<T>() => DockerAppReply<T>.Fail(Code, Detail);
    }

    private async Task<(Failed? Fail, JsonNode? Body)> SendAsync(DockerAppAccess access, HttpMethod method, string path, string? json, CancellationToken ct)
    {
        if (!Uri.TryCreate(access.BaseUrl.TrimEnd('/') + Door + path, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !HeaderValueOk(access.Key))
            return (new Failed(DockerAppCodes.NotConnected, null), null);
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.Key);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout);
        try
        {
            using var response = await factory.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            var text = await ReadBoundedAsync(response.Content, MaxAnswerBytes, limit.Token);
            if (text is null) return (new Failed(DockerAppCodes.TooLarge, null), null);
            JsonNode? node = null;
            if (text.Length > 0)
            {
                try { node = JsonNode.Parse(text); }
                catch (JsonException) { return (new Failed(DockerAppCodes.BadAnswer, null), null); }
            }
            return response.IsSuccessStatusCode ? (null, node) : (Map((int)response.StatusCode, node), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (new Failed(DockerAppCodes.Offline, "timeout"), null); }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException) { return (new Failed(DockerAppCodes.Offline, "unreachable"), null); }
    }

    internal static async Task<string?> ReadBoundedAsync(HttpContent content, int max, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > 0 and var declared && declared > max) return null;
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        int n;
        while ((n = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (memory.Length + n > max) return null;
            memory.Write(buffer, 0, n);
        }
        return Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
    }

    /// <summary>What a status and a refusal code of the door mean here. The door's message is never passed on; its code is kept in the detail for the log only.</summary>
    internal static Failed Map(int status, JsonNode? body)
    {
        var code = Text(body?["error"]?["code"]) ?? Text(body?["code"]) ?? Text(body?["error"]);
        var detail = code is not null && CodeText().IsMatch(code) ? code : null;
        if (status is 401 or 403) return new Failed(DockerAppCodes.Denied, detail);
        if (status >= 500) return new Failed(DockerAppCodes.Offline, detail);
        return detail switch
        {
            "not_found" => new Failed(DockerAppCodes.NotFound, detail),
            "exists" => new Failed(DockerAppCodes.Exists, detail),
            "not_installed" => new Failed(DockerAppCodes.NotInstalled, detail),
            "protected" => new Failed(DockerAppCodes.Protected, detail),
            "system_app" => new Failed(DockerAppCodes.SystemApp, detail),
            _ => new Failed(DockerAppCodes.Refused, detail),
        };
    }

    internal static bool HeaderValueOk(string value) => value.Length is > 0 and <= 512 && value.All(c => c is >= ' ' and <= '~');

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
