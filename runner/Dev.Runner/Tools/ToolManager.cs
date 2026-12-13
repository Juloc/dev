using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Dev.Runner.Tools;

/// <summary>What the page sees of one tool. <see cref="Version"/> is the folder <c>current</c> points to (null: not installed).</summary>
public sealed record ToolStatus(string Name, string? Version, string? Previous, string? Newest, string? LastCheck, string? LastError, bool Automatic, bool Updating);

/// <summary>The stored part of a tool. The installed version is not stored: the link <c>current</c> says it.</summary>
public sealed record ToolRecord(string? Previous = null, string? Newest = null, string? LastCheck = null, string? LastError = null, bool? Automatic = null);

/// <summary>
/// The tools folder: <c>&lt;tools&gt;/&lt;tool&gt;/&lt;version&gt;/</c> and a link <c>current</c> per tool. An update downloads (https only), checks the vendor's checksum, installs beside the old version, self-tests and only then
/// swaps <c>current</c> in one step (a rename). On any failure <c>current</c> stays and the reason is stored. The previous version is kept for the way back; older ones are deleted.
/// </summary>
public sealed class ToolManager(ToolsConfig config, HttpClient http, TimeProvider clock)
{
    public ToolsConfig Config => config;
    readonly ConcurrentDictionary<string, bool> _running = new();
    readonly object _state = new();
    string StatePath => Path.Combine(config.StateDir, "tools.json");
    string ToolDir(ToolDef d) => Path.Combine(config.ToolsDir, d.Name);

    // ---------- state (a JSON file in the state folder; read and written under a lock, replaced by a rename) ----------

    Dictionary<string, ToolRecord> Read()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, ToolRecord>>(File.ReadAllText(StatePath)) ?? []; }
        catch (Exception e) when (e is IOException or JsonException) { return []; }
    }

    ToolRecord Mutate(ToolDef d, Func<ToolRecord, ToolRecord> change)
    {
        Directory.CreateDirectory(config.StateDir);
        // the lock file also serves a second process (the nightly job runs this program again)
        lock (_state)
        using (new FileStream(StatePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var all = Read();
            var next = change(all.GetValueOrDefault(d.Name) ?? new ToolRecord());
            all[d.Name] = next;
            var tmp = StatePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(all));
            File.Move(tmp, StatePath, true);
            return next;
        }
    }

    /// <summary>The client of the updater: redirects followed (GitHub and the CDNs redirect), every address still checked for https.</summary>
    public static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5, UseCookies = false }) { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("werkstatt-runner");
        return client;
    }

    string Now() => clock.GetUtcNow().ToString("O");

    static string Short(string s) => s.Length <= 300 ? s : s[..300];

    // ---------- reading ----------

    /// <summary>The version <c>current</c> points to: the link's target must be one plain version folder of this tool, else null.</summary>
    public string? CurrentVersion(ToolDef d)
    {
        var link = Path.Combine(ToolDir(d), "current");
        try
        {
            var target = new FileInfo(link).LinkTarget ?? new DirectoryInfo(link).LinkTarget;
            return target is not null && ToolRegistry.IsVersion(target) && Directory.Exists(Path.Combine(ToolDir(d), target)) ? target : null;
        }
        catch (IOException) { return null; }
    }

    public ToolStatus Status(ToolDef d)
    {
        var r = Read().GetValueOrDefault(d.Name) ?? new ToolRecord();
        var prev = r.Previous is { } p && ToolRegistry.IsVersion(p) && Directory.Exists(Path.Combine(ToolDir(d), p)) ? p : null;
        return new ToolStatus(d.Name, CurrentVersion(d), prev, r.Newest, r.LastCheck, r.LastError, r.Automatic ?? d.AutomaticDefault, _running.ContainsKey(d.Name));
    }

    public IReadOnlyList<ToolStatus> List() => [.. ToolRegistry.All.Select(Status)];

    public static ToolDef Def(string? name) => ToolRegistry.Find(name) ?? throw new ApiException(404, "not_found", "no such tool");

    /// <summary>The bin folders of the installed tools, each resolved to its version folder (not through <c>current</c>), in front of <paramref name="basePath"/>. A session started with this PATH keeps its versions while an update moves <c>current</c>.</summary>
    public string SessionPath(string? basePath)
    {
        var dirs = new List<string>();
        foreach (var d in ToolRegistry.All)
            if (CurrentVersion(d) is { } v) dirs.Add(Path.Combine(ToolDir(d), v, "bin"));
        if (basePath is { Length: > 0 }) dirs.Add(basePath);
        return string.Join(':', dirs);
    }

    /// <summary>Stores a reason on a tool (the nightly job could not start or ended badly).</summary>
    public void NoteError(string name, string reason) => Mutate(Def(name), r => r with { LastError = Short(reason) });

    // ---------- the switches ----------

    public ToolStatus SetAutomatic(string? name, bool on)
    {
        var d = Def(name);
        Mutate(d, r => r with { Automatic = on });
        return Status(d);
    }

    // ---------- update ----------

    /// <summary>Takes this tool's one update place, or refuses (409). The caller must give it back with <see cref="Release"/>.</summary>
    IDisposable Claim(ToolDef d)
    {
        if (!_running.TryAdd(d.Name, true)) throw new ApiException(409, "update_running", "this tool is being updated or rolled back");
        FileStream? file = null;
        try
        {
            Directory.CreateDirectory(ToolDir(d));
            file = new FileStream(Path.Combine(ToolDir(d), ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);   // a second process (the nightly job)
        }
        catch (IOException)
        {
            _running.TryRemove(d.Name, out _);
            throw new ApiException(409, "update_running", "this tool is being updated by another process");
        }
        return new Claimed(() => { file.Dispose(); _running.TryRemove(d.Name, out _); });
    }

    sealed class Claimed(Action release) : IDisposable { public void Dispose() => release(); }

    /// <summary>Starts an update in the background and returns at once (a download takes longer than the page waits); 409 when this tool is busy. The returned task ends when the update is over.</summary>
    public (ToolStatus Status, Task Done) StartUpdate(string? name, CancellationToken ct = default)
    {
        var d = Def(name);
        var claim = Claim(d);
        var done = Task.Run(async () =>
        {
            using (claim) await UpdateClaimed(d, ct);
        });
        return (Status(d), done);
    }

    /// <summary>An update that is awaited (the nightly job, tests). Failure is stored and returned in the status, never thrown, except 409.</summary>
    public async Task<ToolStatus> UpdateAsync(string? name, CancellationToken ct = default)
    {
        var d = Def(name);
        using (Claim(d)) await UpdateClaimed(d, ct);
        return Status(d);
    }

    async Task UpdateClaimed(ToolDef d, CancellationToken ct)
    {
        string? tmp = null;
        try
        {
            var release = await d.Latest(config, http, ct);
            ToolRegistry.CheckVersion(release.Version);
            Mutate(d, r => r with { Newest = release.Version, LastCheck = Now() });
            var current = CurrentVersion(d);
            if (current == release.Version)
            {
                Mutate(d, r => r with { LastError = null });
                return;
            }
            tmp = Path.Combine(ToolDir(d), ".tmp-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tmp);
            var file = Path.Combine(tmp, "download");
            await ToolArchive.Download(http, config, release.Url, file, ct);
            ToolArchive.VerifyChecksum(file, release.Algorithm, release.DigestHex);
            var root = Path.Combine(tmp, "root");
            await Unpack(d, file, root, release.Version, ct);
            FinishLayout(d, root);
            var final = Path.Combine(ToolDir(d), release.Version);
            var replacesPrevious = Status(d).Previous == release.Version;
            if (Directory.Exists(final)) Directory.Delete(final, true);   // an unfinished or older copy of the same version (never the current one: the versions differ)
            Directory.Move(root, final);
            try { SelfTest(d, release.Version); }
            catch (ToolException)
            {
                Directory.Delete(final, true);
                if (replacesPrevious) Mutate(d, r => r with { Previous = null });
                throw;
            }
            Swap(d, release.Version);
            Mutate(d, r => r with { Previous = current ?? r.Previous, LastError = null, Newest = release.Version });
            Prune(d);
        }
        catch (ToolException e) { Mutate(d, r => r with { LastError = Short(e.Message), LastCheck = Now() }); }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Mutate(d, r => r with { LastError = Short("the update failed: " + e.GetType().Name), LastCheck = Now() });
        }
        finally
        {
            if (tmp is not null) try { Directory.Delete(tmp, true); } catch (IOException) { }
        }
    }

    async Task Unpack(ToolDef d, string file, string root, string version, CancellationToken ct)
    {
        if (d.Kind == ToolKind.Archive)
        {
            ToolArchive.ExtractTarGz(file, root, d.Strip);
            return;
        }
        // npm: the tarball is checked; npm then puts it and what it needs (optional platform parts, its install step) into <root>
        Directory.CreateDirectory(root);
        var psi = new ProcessStartInfo(config.NpmCommand) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, WorkingDirectory = root };
        foreach (var a in new[] { "install", "--prefix", root, "--no-audit", "--no-fund", "--loglevel=error", file }) psi.ArgumentList.Add(a);
        psi.Environment["PATH"] = NodePath();
        psi.Environment["npm_config_update_notifier"] = "false";
        var (code, output) = await Run(psi, TimeSpan.FromMinutes(15), ct);
        if (code != 0) throw new ToolException(Short("npm install failed: " + Last(output)));
    }

    /// <summary>The bin the self-test and PATH use must be <c>&lt;version&gt;/bin/&lt;bin&gt;</c>: npm and dotnet get a link there.</summary>
    void FinishLayout(ToolDef d, string root)
    {
        var bin = Path.Combine(root, "bin", d.Bin);
        if (File.Exists(bin)) return;
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        var inner = d.Kind == ToolKind.Npm ? "../node_modules/.bin/" + d.Bin : "../" + d.Bin;
        if (!File.Exists(Path.GetFullPath(Path.Combine(root, "bin", inner)))) throw new ToolException($"the install holds no {d.Bin} program");
        File.CreateSymbolicLink(bin, inner);
    }

    string NodePath()
    {
        var node = Path.Combine(config.ToolsDir, "node", "current", "bin");
        var path = Environment.GetEnvironmentVariable("PATH");
        return Directory.Exists(node) ? node + ":" + path : path ?? "";
    }

    /// <summary>The self-test: <c>&lt;bin&gt; --version</c> ends with 0 and says the version.</summary>
    void SelfTest(ToolDef d, string version)
    {
        var bin = Path.Combine(ToolDir(d), version, "bin", d.Bin);
        var psi = new ProcessStartInfo(bin) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        psi.ArgumentList.Add("--version");
        psi.Environment["PATH"] = NodePath();
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        (int Code, string Out) result;
        try { result = Run(psi, config.SelfTestWait, default).GetAwaiter().GetResult(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { throw new ToolException("self-test: the program does not start"); }
        if (result.Code != 0) throw new ToolException(Short($"self-test: --version ended with {result.Code}: {Last(result.Out)}"));
        if (!result.Out.Contains(version, StringComparison.Ordinal)) throw new ToolException(Short("self-test: --version does not say " + version));
    }

    static string Last(string s) => s.Trim().Split('\n').LastOrDefault()?.Trim() ?? "";

    static async Task<(int, string)> Run(ProcessStartInfo psi, TimeSpan limit, CancellationToken ct)
    {
        using var p = Process.Start(psi) ?? throw new IOException("a program did not start");
        p.StandardInput.Close();
        var err = p.StandardError.ReadToEndAsync(ct);
        var o = p.StandardOutput.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested) throw;
            throw new ToolException("a program ran too long and was stopped");
        }
        return (p.ExitCode, (await o) + (await err));
    }

    // ---------- current and the way back ----------

    [DllImport("libc", SetLastError = true)]
    static extern int rename(string oldPath, string newPath);

    /// <summary>Moves <c>current</c> to a version in one step: a new link beside it, then a rename over the old one (rename is atomic, so there is no moment without a link).</summary>
    void Swap(ToolDef d, string version)
    {
        var dir = ToolDir(d);
        var tmp = Path.Combine(dir, ".current-" + Guid.NewGuid().ToString("N")[..8]);
        File.CreateSymbolicLink(tmp, version);   // relative: the folder can move as a whole
        if (rename(tmp, Path.Combine(dir, "current")) != 0)
        {
            File.Delete(tmp);
            throw new ToolException("current could not be moved (errno " + Marshal.GetLastWin32Error() + ")");
        }
    }

    /// <summary>Everything but <c>current</c> and the previous version goes.</summary>
    void Prune(ToolDef d)
    {
        var keep = new HashSet<string?> { CurrentVersion(d), Status(d).Previous };
        foreach (var dir in Directory.EnumerateDirectories(ToolDir(d)))
        {
            var name = Path.GetFileName(dir);
            if (keep.Contains(name) || new DirectoryInfo(dir).LinkTarget is not null) continue;
            if (ToolRegistry.IsVersion(name) || name.StartsWith(".tmp-", StringComparison.Ordinal))
                try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    /// <summary>Swaps <c>current</c> back to the previous version (after its own self-test); the version it leaves becomes the previous one, so a second rollback goes forward again.</summary>
    public ToolStatus Rollback(string? name)
    {
        var d = Def(name);
        using (Claim(d))
        {
            var prev = Status(d).Previous ?? throw new ApiException(409, "no_previous", "there is no previous version to go back to");
            var current = CurrentVersion(d);
            try
            {
                SelfTest(d, prev);
                Swap(d, prev);
                Mutate(d, r => r with { Previous = current, LastError = null });
            }
            catch (ToolException e) { Mutate(d, r => r with { LastError = Short("rollback failed: " + e.Message) }); }
        }
        return Status(d);
    }
}
