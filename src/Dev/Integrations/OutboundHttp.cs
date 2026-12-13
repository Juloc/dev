using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Dev.Integrations;

/// <summary>Why a call failed, before a client types it for its caller.</summary>
internal sealed record Failure(string Code, string? Detail);

/// <summary>The four codes of a client that the shared send can answer with itself.</summary>
internal readonly record struct OutboundCodes(string NotSet, string Offline, string TooLarge, string BadAnswer);

/// <summary>
/// What the runner client and the docker app client share (one copy, no line twice): the send with the key only in the Authorization header, a time limit, an answer read only up to a cap, no redirect (the handler of the named client),
/// the check of a header value, and the mapping of every failure to a code. Nothing is thrown for the network, a status or a body; a cancellation by the caller is rethrown. A success body of a JSON call must be a JSON object, anything else is a bad answer.
/// </summary>
internal static partial class OutboundHttp
{
    public const int MaxAnswerBytes = 256 * 1024;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    /// <summary>The limit of the HttpClient itself, a little above <see cref="Timeout"/>.</summary>
    public static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(8);

    [GeneratedRegex(@"^[a-z0-9_.-]{1,40}$")]
    private static partial Regex CodeText();

    /// <summary>A header value of ours: printable ASCII only, so nothing can add a line to the request.</summary>
    public static bool HeaderValueOk(string value) => value.Length is > 0 and <= 512 && value.All(c => c is >= ' ' and <= '~');

    /// <summary>One JSON call: the failure (null when it worked) and the answer, a JSON object.</summary>
    public static async Task<(Failure? Fail, JsonObject? Body)> JsonAsync(IHttpClientFactory factory, string clientName, OutboundCodes codes, string baseUrl, string key,
        HttpMethod method, string path, string? json, Func<int, JsonNode?, Failure> map, CancellationToken ct)
    {
        var (fail, value) = await CallAsync<JsonObject>(factory, clientName, codes, baseUrl, key, method, path, json, map, async (response, token) =>
        {
            var text = await ReadBoundedAsync(response.Content, MaxAnswerBytes, token);
            if (text is null) return (new Failure(codes.TooLarge, null), null);
            return ParseObject(text) is { } o ? (null, o) : (new Failure(codes.BadAnswer, null), null);
        }, ct);
        return (fail, value);
    }

    /// <summary>One call that answers bytes (a picture), at most <paramref name="max"/> of them, never empty.</summary>
    public static Task<(Failure? Fail, byte[]? Body)> BytesAsync(IHttpClientFactory factory, string clientName, OutboundCodes codes, string baseUrl, string key,
        string path, int max, Func<int, JsonNode?, Failure> map, CancellationToken ct) =>
        CallAsync<byte[]>(factory, clientName, codes, baseUrl, key, HttpMethod.Get, path, null, map, async (response, token) =>
        {
            if (response.Content.Headers.ContentLength is > 0 and var declared && declared > max) return (new Failure(codes.TooLarge, null), null);
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var memory = new MemoryStream();
            var buffer = new byte[8192];
            int n;
            while ((n = await stream.ReadAsync(buffer, token)) > 0)
            {
                if (memory.Length + n > max) return (new Failure(codes.TooLarge, null), null);
                memory.Write(buffer, 0, n);
            }
            return memory.Length == 0 ? (new Failure(codes.BadAnswer, null), null) : (null, memory.ToArray());
        }, ct);

    private static async Task<(Failure? Fail, T? Value)> CallAsync<T>(IHttpClientFactory factory, string clientName, OutboundCodes codes, string baseUrl, string key,
        HttpMethod method, string path, string? json, Func<int, JsonNode?, Failure> map,
        Func<HttpResponseMessage, CancellationToken, Task<(Failure? Fail, T? Value)>> onSuccess, CancellationToken ct) where T : class
    {
        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + path, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !HeaderValueOk(key))
            return (new Failure(codes.NotSet, null), null);
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout);
        try
        {
            using var response = await factory.CreateClient(clientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (response.IsSuccessStatusCode) return await onSuccess(response, limit.Token);
            var text = await ReadBoundedAsync(response.Content, MaxAnswerBytes, limit.Token);
            return (map((int)response.StatusCode, text is null ? null : ParseNode(text)), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (new Failure(codes.Offline, "timeout"), null); }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException) { return (new Failure(codes.Offline, "unreachable"), null); }
    }

    /// <summary>The body as text, or null when it is longer than <paramref name="max"/> bytes (read piece by piece, so a long or endless answer is never held).</summary>
    public static async Task<string?> ReadBoundedAsync(HttpContent content, int max, CancellationToken ct)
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

    private static JsonNode? ParseNode(string text)
    {
        try { return text.Length == 0 ? null : JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }

    private static JsonObject? ParseObject(string text) => ParseNode(text) as JsonObject;

    /// <summary>The short code of a refusal, in either shape: base's flat <c>{"error":"code"}</c> or <c>{"error":{"code":"code"}}</c> (or a top-level <c>code</c>); null when there is none or it is not a short code. Its message is never read.</summary>
    public static string? ErrorCode(JsonNode? body)
    {
        var error = body.Field("error");
        var code = error.Str() ?? error.Field("code").Str() ?? body.Field("code").Str();
        return code is not null && CodeText().IsMatch(code) ? code : null;
    }
}

/// <summary>Null-safe reading of an answer: a field of something that is not an object is null, never an exception.</summary>
internal static class JsonRead
{
    public static JsonNode? Field(this JsonNode? n, string key) => n is JsonObject o ? o[key] : null;

    public static string? Str(this JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static bool Flag(this JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public static int Int(this JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;

    public static long? Long(this JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : null;
}
