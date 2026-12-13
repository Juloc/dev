using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Dev.Runner;

/// <summary>The settings of the tool screenshot. They come from the environment: RUNNER_SHOT_CMD (the words in front of the walkthrough, default "devq nice -n 10") and RUNNER_SHOT_TIMEOUT_MINUTES (1 to 60, default 20).</summary>
public sealed record ShotSettings(string Command = "devq nice -n 10", TimeSpan? Timeout = null)
{
    public TimeSpan Limit => Timeout ?? TimeSpan.FromMinutes(20);

    public static ShotSettings FromEnvironment(Func<string, string?> get)
    {
        var cmd = get("RUNNER_SHOT_CMD") is { Length: > 0 } c ? c : "devq nice -n 10";
        TimeSpan? limit = get("RUNNER_SHOT_TIMEOUT_MINUTES") is { Length: > 0 } m
            ? int.TryParse(m, NumberStyles.None, CultureInfo.InvariantCulture, out var min) && min is >= 1 and <= 60 ? TimeSpan.FromMinutes(min) : throw new InvalidOperationException("RUNNER_SHOT_TIMEOUT_MINUTES must be 1 to 60")
            : null;
        return new ShotSettings(cmd, limit);
    }
}

public sealed record ShotPage(string? Name, string? Path);
public sealed record ShotRun(string Id, string Time, bool Ok, string? Error, IReadOnlyList<string> Files);

/// <summary>The tool screenshot: the pictures of the app being built, made by the base's picture mode (base/tools/walkthrough.sh --pictures). A program with an argument list, never a shell string; one run per session at a time.</summary>
public sealed partial class ShotTools(ShotSettings settings, string stateDir, TimeProvider clock)
{
    public const int MaxPages = 8, MaxRuns = 10, MaxName = 40, MaxPath = 200, TailLines = 20, MaxLineLength = 300;
    public const string CannotRun = "cannot_run";
    readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex NameRx();
    [GeneratedRegex(@"^\d{8}-\d{6}$")]
    private static partial Regex RunIdRx();
    [GeneratedRegex(@"^[a-z0-9-]+\.png$")]
    private static partial Regex FileRx();

    public static string SessionDir(string stateDir, Guid session) => Path.Combine(stateDir, "shots", session.ToString("D"));

    /// <summary>1 to 8 pages; a name is kebab-case up to 40 characters, a path starts with "/", is up to 200 characters and has no "..", no white space, no quote and no control character.</summary>
    public static IReadOnlyList<ShotPage> Validate(IReadOnlyList<ShotPage>? pages)
    {
        if (pages is null || pages.Count is 0 or > MaxPages) throw Bad($"give 1 to {MaxPages} pages");
        var seen = new HashSet<string>();
        foreach (var p in pages)
        {
            if (p?.Name is not { Length: > 0 and <= MaxName } n || !NameRx().IsMatch(n)) throw Bad($"a page name is kebab-case, up to {MaxName} characters");
            if (!seen.Add(n)) throw Bad($"the page name {n} is used twice");
            if (p.Path is not { Length: > 0 and <= MaxPath } path || path[0] != '/' || path.Contains("..", StringComparison.Ordinal)
                || path.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or '\'' or '`' or '\\' or '=')
                || path.StartsWith("//", StringComparison.Ordinal))
                throw Bad($"the path of {n} must start with /, be up to {MaxPath} characters, with no .., space, quote or =");
        }
        return pages;
    }

    static ApiException Bad(string text) => new(400, "invalid_input", text);

    /// <summary>The command: the configured words, then bash base/tools/walkthrough.sh --pictures &lt;folder&gt; and the pages as ONE argument ("name=path name=path").</summary>
    public List<string> Argv(string folder, IReadOnlyList<ShotPage> pages)
    {
        var argv = settings.Command.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        argv.AddRange(["bash", "base/tools/walkthrough.sh", "--pictures", folder, string.Join(' ', pages.Select(p => $"{p.Name}={p.Path}"))]);
        return argv;
    }

    public async Task<ShotRun> Take(Guid session, string projectDir, IReadOnlyList<ShotPage> pages, CancellationToken ct)
    {
        pages = Validate(pages);
        var gate = _gates.GetOrAdd(session, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, CancellationToken.None)) throw new ApiException(409, "shot_running", "pictures of this session are still being made");
        try
        {
            var root = SessionDir(stateDir, session);
            Directory.CreateDirectory(root);
            var at = clock.GetUtcNow();
            string id;
            while (Directory.Exists(Path.Combine(root, id = at.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)))) at = at.AddSeconds(1);
            var folder = Path.Combine(root, id);
            Directory.CreateDirectory(folder);
            int exit;
            bool timedOut;
            using var log = new MemoryStream();
            (exit, timedOut) = await BuildTools.Exec(Argv(folder, pages), projectDir, log, 256 * 1024, settings.Limit, ct);
            var files = Directory.EnumerateFiles(folder).Select(Path.GetFileName).OfType<string>().Where(f => FileRx().IsMatch(f)).Order(StringComparer.Ordinal).ToList();
            string? error = null;
            if (timedOut) error = $"the pictures were stopped after {(int)settings.Limit.TotalMinutes} minutes";
            else if (exit == 3) error = CannotRun;
            else if (exit != 0) error = exit < 0 ? "the picture run could not be started" : Tail(log);
            else if (files.Count == 0) error = "the run made no pictures";
            Prune(root);
            return new ShotRun(id, at.ToString("O"), error is null, error, files);
        }
        finally { gate.Release(); }
    }

    static string Tail(MemoryStream log)
    {
        var lines = Encoding.UTF8.GetString(log.ToArray()).Split('\n')
            .Select(l => new string(l.Where(c => !char.IsControl(c) || c == '\t').ToArray()).TrimEnd())
            .Where(l => l.Length > 0).TakeLast(TailLines).Select(l => l.Length <= MaxLineLength ? l : l[..MaxLineLength]);
        return string.Join('\n', lines);
    }

    /// <summary>Keeps the newest 10 run folders of a session.</summary>
    static void Prune(string root)
    {
        var runs = Directory.EnumerateDirectories(root).Where(d => RunIdRx().IsMatch(Path.GetFileName(d))).OrderBy(d => d, StringComparer.Ordinal).ToList();
        foreach (var old in runs.Take(Math.Max(0, runs.Count - MaxRuns)))
            try { Directory.Delete(old, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The path of one picture, or null: run id and file name must match their patterns, the file must be a plain file (no link) inside that session's folder.</summary>
    public static string? Resolve(string stateDir, Guid session, string runId, string file)
    {
        if (!RunIdRx().IsMatch(runId) || !FileRx().IsMatch(file)) return null;
        var root = Path.GetFullPath(SessionDir(stateDir, session)) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, runId, file));
        if (!path.StartsWith(root, StringComparison.Ordinal)) return null;
        var info = new FileInfo(path);
        var dir = new DirectoryInfo(Path.Combine(root, runId));
        return info.Exists && info.LinkTarget is null && dir.LinkTarget is null ? path : null;
    }
}
