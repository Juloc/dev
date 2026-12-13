using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Dev.Runner.Tools;

/// <summary>A failure of the updater with a short reason that is stored and shown. Never carries a URL with a secret.</summary>
public sealed class ToolException(string message) : Exception(message);

/// <summary>Downloading, checking and unpacking: HTTPS only, the vendor's checksum checked with .NET's own hashes, an archive never writes outside its folder.</summary>
public static class ToolArchive
{
    public const long MaxMetadata = 8 * 1024 * 1024;
    public const long MaxDownload = 1L << 30;
    public const long MaxUnpacked = 2L << 30;

    /// <summary>Only https; plain http only for a loopback host and only when the config allows it (tests).</summary>
    public static Uri CheckUrl(string? text, ToolsConfig cfg)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) throw new ToolException("a download address is not valid");
        var ok = uri.Scheme == Uri.UriSchemeHttps || (cfg.AllowLoopbackHttp && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
        return ok ? uri : throw new ToolException("a download address is not https");
    }

    public static async Task<string> GetText(HttpClient http, ToolsConfig cfg, string url, CancellationToken ct)
    {
        var uri = CheckUrl(url, cfg);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, limit.Token);
        if (!response.IsSuccessStatusCode) throw new ToolException($"{uri.Host} answered {(int)response.StatusCode}");
        await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await stream.ReadAsync(buf, limit.Token)) > 0)
        {
            if (ms.Length + n > MaxMetadata) throw new ToolException("a version list is too large");
            ms.Write(buf, 0, n);
        }
        return System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    public static async Task Download(HttpClient http, ToolsConfig cfg, Uri uri, string file, CancellationToken ct)
    {
        CheckUrl(uri.ToString(), cfg);
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new ToolException($"{uri.Host} answered {(int)response.StatusCode}");
        CheckUrl(response.RequestMessage?.RequestUri?.ToString(), cfg);   // after redirects, still https
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
        var buf = new byte[81920];
        long total = 0;
        int n;
        while ((n = await stream.ReadAsync(buf, ct)) > 0)
        {
            total += n;
            if (total > MaxDownload) throw new ToolException("the download is too large");
            output.Write(buf, 0, n);
        }
    }

    /// <summary>The file's hash (sha256 or sha512) against the vendor's hex digest, in constant time. A mismatch is an error and nothing is installed.</summary>
    public static void VerifyChecksum(string file, string algorithm, string expectedHex)
    {
        byte[] want;
        try { want = Convert.FromHexString(expectedHex.Trim()); }
        catch (FormatException) { throw new ToolException("the vendor's checksum is not readable"); }
        using var input = File.OpenRead(file);
        var got = algorithm switch
        {
            "sha256" => SHA256.HashData(input),
            "sha512" => SHA512.HashData(input),
            _ => throw new ToolException("unknown checksum kind"),
        };
        if (!CryptographicOperations.FixedTimeEquals(got, want)) throw new ToolException("the checksum does not match the vendor's");
    }

    /// <summary>The digest of a file name in a checksums file ("hex  name" per line).</summary>
    public static string FromSums(string sums, string fileName)
    {
        foreach (var line in sums.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].Trim().TrimStart('*') == fileName) return parts[0];
        }
        throw new ToolException("the vendor's checksum list has no entry for the file");
    }

    /// <summary>Unpacks a .tar.gz below <paramref name="dest"/>, dropping the first <paramref name="strip"/> path parts. A path with .., an absolute path, a link leaving the folder or an entry below a link is an error. Files, folders, links and hard links (copied from their target in the folder) are written; any other entry type is an error.</summary>
    public static void ExtractTarGz(string file, string dest, int strip)
    {
        Directory.CreateDirectory(dest);
        var root = Path.GetFullPath(dest).TrimEnd('/') + "/";
        long total = 0;
        using var gz = new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
        using var tar = new TarReader(gz);
        while (tar.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes) continue;
            var target = Inside(root, dest, entry.Name, strip, entry.Name.StartsWith('/'));
            if (target is null) continue;
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    NoLinkOnWay(root, target);
                    Directory.CreateDirectory(target);
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                    total += entry.Length;
                    if (total > MaxUnpacked) throw new ToolException("the archive is too large");
                    Prepare(root, target);
                    entry.ExtractToFile(target, true);
                    break;
                case TarEntryType.SymbolicLink:
                    var link = entry.LinkName;
                    if (string.IsNullOrEmpty(link) || link.StartsWith('/') || !LinkStaysInside(root, Path.GetDirectoryName(target)!, link))
                        throw new ToolException("the archive holds a link that leaves its folder");
                    Prepare(root, target);
                    File.CreateSymbolicLink(target, link);
                    break;
                case TarEntryType.HardLink:
                    // the target is a path in the archive: copy that file (it must already be written, a plain file inside the folder)
                    var from = Inside(root, dest, entry.LinkName ?? "", strip, (entry.LinkName ?? "").StartsWith('/'));
                    if (from is null) throw new ToolException("the archive holds a link that leaves its folder");
                    NoLinkOnWay(root, from);
                    var info = new FileInfo(from);
                    if (!info.Exists || info.LinkTarget is not null) throw new ToolException("the archive holds a hard link to a file it does not hold");
                    total += info.Length;
                    if (total > MaxUnpacked) throw new ToolException("the archive is too large");
                    Prepare(root, target);
                    File.Copy(from, target, true);
                    break;
                default:
                    throw new ToolException("the archive holds an entry of a kind that is not allowed");
            }
        }
    }

    /// <summary>The full path of an archive path below <paramref name="dest"/> after dropping <paramref name="strip"/> parts, or null when nothing is left. An unsafe path is an error.</summary>
    static string? Inside(string root, string dest, string name, int strip, bool absolute)
    {
        var parts = name.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToList();
        if (absolute || parts.Contains("..") || parts.Any(p => p.Contains('\0'))) throw new ToolException("the archive holds an unsafe path");
        if (parts.Count <= strip) return null;
        var target = Path.GetFullPath(Path.Combine(dest, string.Join('/', parts.Skip(strip))));
        return target.StartsWith(root, StringComparison.Ordinal) ? target : throw new ToolException("the archive holds an unsafe path");
    }

    /// <summary>Makes the folder of a file and refuses a link on the way or at the file itself (a write would go through it).</summary>
    static void Prepare(string root, string target)
    {
        NoLinkOnWay(root, target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (new FileInfo(target).LinkTarget is not null) throw new ToolException("the archive writes over a link");
    }

    /// <summary>Every existing part of the path below the root, up to the parent of the entry, must be a real folder: a link made earlier would lead the write elsewhere.</summary>
    static void NoLinkOnWay(string root, string target)
    {
        var current = root.TrimEnd('/');
        var rest = target[root.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in rest.Take(rest.Length - 1))
        {
            current += "/" + part;
            if (new FileInfo(current).LinkTarget is not null) throw new ToolException("the archive writes below a link");
        }
    }

    /// <summary>Follows a link's text from its folder as the system would: an existing link on the way is resolved to its real place, and after a part that does not exist yet no .. may follow (a link made later could change its meaning). The result must stay in the folder.</summary>
    static bool LinkStaysInside(string root, string from, string link)
    {
        var current = from;
        var unknown = false;
        foreach (var part in link.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (unknown) return false;
                current = Path.GetDirectoryName(current) ?? "/";
            }
            else
            {
                current = Path.Combine(current, part);
                var info = new FileInfo(current);
                if (info.LinkTarget is not null)
                {
                    var real = info.ResolveLinkTarget(true)?.FullName;
                    if (real is null) unknown = true;
                    else current = real;
                }
                else if (!info.Exists && !Directory.Exists(current)) unknown = true;
            }
            if (!(current + "/").StartsWith(root, StringComparison.Ordinal)) return false;
        }
        return true;
    }
}
