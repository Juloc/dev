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

    /// <summary>Unpacks a .tar.gz below <paramref name="dest"/>, dropping the first <paramref name="strip"/> path parts. A path with .., an absolute path or a link leaving the folder is an error; only files, folders and inside links are written.</summary>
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
            var parts = entry.Name.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToList();
            if (entry.Name.StartsWith('/') || parts.Contains("..") || parts.Any(p => p.Contains('\0'))) throw new ToolException("the archive holds an unsafe path");
            if (parts.Count <= strip) continue;
            var target = Path.GetFullPath(Path.Combine(dest, string.Join('/', parts.Skip(strip))));
            if (!target.StartsWith(root, StringComparison.Ordinal)) throw new ToolException("the archive holds an unsafe path");
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(target);
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                    total += entry.Length;
                    if (total > MaxUnpacked) throw new ToolException("the archive is too large");
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, true);
                    break;
                case TarEntryType.SymbolicLink:
                    var link = entry.LinkName;
                    var resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(target)!, link));
                    if (string.IsNullOrEmpty(link) || link.StartsWith('/') || !(resolved + "/").StartsWith(root, StringComparison.Ordinal))
                        throw new ToolException("the archive holds a link that leaves its folder");
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.CreateSymbolicLink(target, link);
                    break;
                default:
                    break;   // hard links, devices, fifos: not written
            }
        }
    }
}
