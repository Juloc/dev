using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dev.Runner;
using Dev.Runner.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Http;

namespace Dev.Runner.Tests;

/// <summary>A local stand-in for GitHub: a releases answer, an archive and a checksums file. Nothing is ever downloaded from the internet.</summary>
public sealed class StubVendor : IAsyncDisposable
{
    public static string GhArch => RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "amd64";
    readonly WebApplication _app;
    public string Version = "1.0.0";
    /// <summary>The body of bin/gh in the archive; {v} is the version.</summary>
    public string Script = "#!/bin/sh\necho \"gh version {v}\"\n";
    public bool WrongChecksum;
    public SemaphoreSlim? DownloadGate;
    public int Downloads;
    public string Url { get; }

    public StubVendor()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        _app = b.Build();
        _app.MapGet("/repos/cli/cli/releases/latest", () =>
        {
            var v = Version;
            return Results.Json(new
            {
                tag_name = "v" + v,
                assets = new object[]
                {
                    new { name = $"gh_{v}_linux_{GhArch}.tar.gz", browser_download_url = Url + $"/dl/gh_{v}_linux_{GhArch}.tar.gz" },
                    new { name = $"gh_{v}_checksums.txt", browser_download_url = Url + $"/dl/gh_{v}_checksums.txt" },
                },
            });
        });
        _app.MapGet("/dl/{file}", async (string file) =>
        {
            var v = Version;
            if (file.EndsWith("checksums.txt"))
            {
                var sum = WrongChecksum ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(Archive(v))).ToLowerInvariant();
                return Results.Text($"{sum}  gh_{v}_linux_{GhArch}.tar.gz\n{new string('a', 64)}  other.zip\n");
            }
            Interlocked.Increment(ref Downloads);
            if (DownloadGate is { } gate) await gate.WaitAsync();
            return Results.Bytes(Archive(v), "application/gzip");
        });
        _app.StartAsync().GetAwaiter().GetResult();
        Url = _app.Urls.First().TrimEnd('/');
    }

    readonly Dictionary<string, byte[]> _cache = [];
    // the same bytes for the checksum and the download (a tar holds times, so it is made once)
    public byte[] Archive(string v) { lock (_cache) return _cache.TryGetValue(v + Script, out var b) ? b : _cache[v + Script] = Make(v); }

    byte[] Make(string v) => TarGz((($"gh_{v}_linux_{GhArch}/bin/gh"), Script.Replace("{v}", v), true));

    public static byte[] TarGz(params (string Name, string Content, bool Exec)[] files)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, true))
        using (var tar = new TarWriter(gz, TarEntryFormat.Pax, true))
            foreach (var (name, content, exec) in files)
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)),
                    Mode = exec ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute : UnixFileMode.UserRead | UnixFileMode.UserWrite,
                });
        return ms.ToArray();
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class ToolsTests : IAsyncLifetime
{
    readonly string _root = Directory.CreateTempSubdirectory("runner-tools-").FullName;
    readonly StubVendor _vendor = new();
    ToolManager _tools = null!;
    string ToolsDir => Path.Combine(_root, "tools");

    public ValueTask InitializeAsync()
    {
        _tools = Make();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _vendor.DisposeAsync();
        Directory.Delete(_root, true);
    }

    ToolsConfig Config(params string[] nightly) => new(ToolsDir, Path.Combine(_root, "state"), TimeSpan.FromHours(3.5), nightly.Length > 0 ? nightly : ["/bin/true"],
        GithubApi: _vendor.Url, AllowLoopbackHttp: true);

    ToolManager Make(ToolsConfig? cfg = null) => new(cfg ?? Config(), new HttpClient(), TimeProvider.System);

    string? Current(string tool) => new FileInfo(Path.Combine(ToolsDir, tool, "current")).LinkTarget;

    [Fact]
    public async Task An_update_installs_checks_and_moves_current()
    {
        var s = await _tools.UpdateAsync("gh");
        Assert.Null(s.LastError);
        Assert.Equal("1.0.0", s.Version);
        Assert.Equal("1.0.0", s.Newest);
        Assert.Equal("1.0.0", Current("gh"));
        Assert.True(File.Exists(Path.Combine(ToolsDir, "gh", "current", "bin", "gh")));
        Assert.DoesNotContain(Directory.EnumerateDirectories(Path.Combine(ToolsDir, "gh")), d => Path.GetFileName(d).StartsWith(".tmp-"));
        // up to date: nothing is downloaded again
        var before = _vendor.Downloads;
        await _tools.UpdateAsync("gh");
        Assert.Equal(before, _vendor.Downloads);
    }

    [Fact]
    public async Task A_wrong_checksum_installs_nothing_and_current_stays()
    {
        await _tools.UpdateAsync("gh");
        _vendor.Version = "2.0.0";
        _vendor.WrongChecksum = true;
        var s = await _tools.UpdateAsync("gh");
        Assert.Contains("checksum", s.LastError);
        Assert.Equal("1.0.0", s.Version);
        Assert.Equal("1.0.0", Current("gh"));
        Assert.False(Directory.Exists(Path.Combine(ToolsDir, "gh", "2.0.0")));
        Assert.Equal("2.0.0", s.Newest);
    }

    [Theory]
    [InlineData("#!/bin/sh\nexit 1\n", "ended with 1")]
    [InlineData("#!/bin/sh\necho \"gh version 9.9.9\"\n", "does not say 2.0.0")]
    public async Task A_failed_self_test_leaves_current_and_stores_the_reason(string script, string reason)
    {
        await _tools.UpdateAsync("gh");
        _vendor.Version = "2.0.0";
        _vendor.Script = script;
        var s = await _tools.UpdateAsync("gh");
        Assert.Contains(reason, s.LastError);
        Assert.Equal("1.0.0", Current("gh"));
        Assert.False(Directory.Exists(Path.Combine(ToolsDir, "gh", "2.0.0")));
        // the reason is stored: a new manager reads it from the state file
        Assert.Contains(reason, Make().Status(ToolManager.Def("gh")).LastError);
        // a good version afterwards clears it
        _vendor.Script = "#!/bin/sh\necho \"gh version {v}\"\n";
        Assert.Null((await _tools.UpdateAsync("gh")).LastError);
        Assert.Equal("2.0.0", Current("gh"));
    }

    [Fact]
    public async Task Rollback_swaps_back_and_older_versions_are_deleted()
    {
        await _tools.UpdateAsync("gh");
        _vendor.Version = "2.0.0";
        await _tools.UpdateAsync("gh");
        _vendor.Version = "3.0.0";
        var s = await _tools.UpdateAsync("gh");
        Assert.Equal(("3.0.0", "2.0.0"), (s.Version, s.Previous));
        Assert.False(Directory.Exists(Path.Combine(ToolsDir, "gh", "1.0.0")));

        s = _tools.Rollback("gh");
        Assert.Equal(("2.0.0", "3.0.0"), (s.Version, s.Previous));
        Assert.Equal("2.0.0", Current("gh"));
        s = _tools.Rollback("gh");   // and forward again
        Assert.Equal("3.0.0", s.Version);
    }

    [Fact]
    public void Rollback_without_a_previous_version_is_refused()
    {
        var e = Assert.Throws<ApiException>(() => _tools.Rollback("gh"));
        Assert.Equal(("no_previous", 409), (e.Code, e.Status));
    }

    [Theory]
    [InlineData("1.2.3", true)]
    [InlineData("22.11.0", true)]
    [InlineData("1.2.3-rc.1", true)]
    [InlineData("10.0.100", true)]
    [InlineData("../1.2.3", false)]
    [InlineData("1.2.3/x", false)]
    [InlineData("1..2", false)]
    [InlineData(".1.2", false)]
    [InlineData("v1.2.3", false)]
    [InlineData("1.2.3+build", false)]
    [InlineData("1.2.3;rm", false)]
    [InlineData("current", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Version_strings_are_plain(string? v, bool ok) => Assert.Equal(ok, ToolRegistry.IsVersion(v));

    [Theory]
    [InlineData("../etc")]
    [InlineData("gh/../x")]
    [InlineData("GH")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("unknown")]
    public void Only_names_of_the_registry_are_accepted(string? name)
    {
        Assert.Equal(404, Assert.Throws<ApiException>(() => ToolManager.Def(name)).Status);
        Assert.Throws<ApiException>(() => _tools.StartUpdate(name));
        Assert.Throws<ApiException>(() => _tools.Rollback(name));
        Assert.Throws<ApiException>(() => _tools.SetAutomatic(name, true));
        Assert.False(Directory.Exists(ToolsDir) && Directory.EnumerateFileSystemEntries(ToolsDir).Any());
    }

    [Fact]
    public async Task A_vendor_version_with_path_tricks_is_not_installed()
    {
        _vendor.Version = "1.0.0";
        var bad = new StubVendor { Version = "../../evil" };
        await using (bad)
        {
            var t = Make(Config() with { GithubApi = bad.Url });
            var s = await t.UpdateAsync("gh");
            Assert.Contains("plain version", s.LastError);
            Assert.Null(s.Version);
        }
        Assert.False(Directory.Exists(Path.Combine(_root, "evil")));
    }

    [Fact]
    public async Task A_second_update_of_the_same_tool_is_refused_while_one_runs()
    {
        _vendor.DownloadGate = new SemaphoreSlim(0);
        var (status, done) = _tools.StartUpdate("gh");
        Assert.True(_tools.Status(ToolManager.Def("gh")).Updating);
        var e = Assert.Throws<ApiException>(() => _tools.StartUpdate("gh"));
        Assert.Equal(("update_running", 409), (e.Code, e.Status));
        Assert.Equal(409, Assert.Throws<ApiException>(() => _tools.Rollback("gh")).Status);
        // another process (the nightly job) is held out by the file lock as well
        var other = Make();
        Assert.Equal(409, Assert.Throws<ApiException>(() => other.StartUpdate("gh")).Status);
        _vendor.DownloadGate.Release();
        await done;
        Assert.False(_tools.Status(ToolManager.Def("gh")).Updating);
        Assert.Equal("1.0.0", Current("gh"));
        _ = status;
        await _tools.StartUpdate("gh").Done;   // free again
    }

    [Fact]
    public void Automatic_defaults_and_the_switch_are_stored()
    {
        var auto = _tools.List().ToDictionary(t => t.Name, t => t.Automatic);
        Assert.Equal(new[] { "claude-code", "codex", "dotnet", "gh", "node" }, auto.Keys.Order());
        Assert.False(auto["dotnet"]);
        Assert.All(new[] { "claude-code", "codex", "node", "gh" }, n => Assert.True(auto[n]));
        _tools.SetAutomatic("dotnet", true);
        _tools.SetAutomatic("gh", false);
        var again = Make();
        Assert.True(again.Status(ToolManager.Def("dotnet")).Automatic);
        Assert.False(again.Status(ToolManager.Def("gh")).Automatic);
    }

    [Fact]
    public async Task The_nightly_run_picks_only_automatic_tools_one_after_another()
    {
        var log = Path.Combine(_root, "nightly.log");
        var stub = Path.Combine(_root, "stub-queue.sh");
        // args are: tools update <name>
        File.WriteAllText(stub, $"#!/bin/sh\necho \"$1 $2 $3\" >> '{log}'\n");
        File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var tools = Make(Config(stub));
        tools.SetAutomatic("gh", false);
        tools.SetAutomatic("dotnet", false);
        var started = await new ToolNightly(tools, TimeProvider.System).RunOnce(default);
        Assert.Equal(new[] { "claude-code", "codex", "node" }, started);
        Assert.Equal(new[] { "tools update claude-code", "tools update codex", "tools update node" }, File.ReadAllLines(log));
    }

    [Fact]
    public async Task A_nightly_job_that_cannot_start_is_stored_as_the_tools_error()
    {
        var tools = Make(Config("/nonexistent/queue"));
        await new ToolNightly(tools, TimeProvider.System).RunOnce(default);
        Assert.Contains("could not start", tools.Status(ToolManager.Def("gh")).LastError);
    }

    [Fact]
    public void The_nightly_time_comes_from_the_clock()
    {
        var at = TimeSpan.FromHours(3.5);
        var utc = TimeZoneInfo.Utc;
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 3, 30, 0, TimeSpan.Zero), ToolNightly.NextRun(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero), at, utc));
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 3, 30, 0, TimeSpan.Zero), ToolNightly.NextRun(new DateTimeOffset(2026, 12, 13, 2, 0, 0, TimeSpan.Zero), at, utc));
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 3, 30, 0, TimeSpan.Zero), ToolNightly.NextRun(new DateTimeOffset(2026, 12, 13, 3, 30, 0, TimeSpan.Zero), at, utc));
    }

    [Fact]
    public async Task A_session_path_names_the_version_folder_not_the_link()
    {
        await _tools.UpdateAsync("gh");
        var path = _tools.SessionPath("/usr/bin");
        Assert.Equal(Path.Combine(ToolsDir, "gh", "1.0.0", "bin") + ":/usr/bin", path);
        Assert.DoesNotContain("current", path);
    }

    [Fact]
    public void An_archive_may_not_write_outside_its_folder()
    {
        var dest = Path.Combine(_root, "unpack");
        string Pack(string name, byte[] data) { var f = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".tgz"); File.WriteAllBytes(f, data); return f; }
        foreach (var name in new[] { "x/../../evil", "/abs/evil" })
        {
            var f = Pack(name, StubVendor.TarGz((name, "x", false)));
            Assert.Throws<ToolException>(() => ToolArchive.ExtractTarGz(f, dest, 0));
        }
        Assert.False(File.Exists(Path.Combine(_root, "evil")));

        // a link that leaves the folder
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, true))
        using (var tar = new TarWriter(gz, TarEntryFormat.Pax, true))
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "pkg/link") { LinkName = "../../../etc" });
        var linkFile = Pack("l", ms.ToArray());
        Assert.Throws<ToolException>(() => ToolArchive.ExtractTarGz(linkFile, dest, 1));
    }

    [Fact]
    public void Checksums_are_read_from_the_vendors_list_and_compared()
    {
        var file = Path.Combine(_root, "f.bin");
        File.WriteAllText(file, "hello");
        var sha256 = Convert.ToHexString(SHA256.HashData("hello"u8)).ToLowerInvariant();
        ToolArchive.VerifyChecksum(file, "sha256", sha256);
        ToolArchive.VerifyChecksum(file, "sha256", sha256.ToUpperInvariant());
        Assert.Throws<ToolException>(() => ToolArchive.VerifyChecksum(file, "sha256", new string('0', 64)));
        Assert.Throws<ToolException>(() => ToolArchive.VerifyChecksum(file, "sha256", "nothex"));
        Assert.Equal(sha256, ToolArchive.FromSums($"{sha256}  a.tar.gz\n{new string('1', 64)} *b.zip\n", "a.tar.gz"));
        Assert.Throws<ToolException>(() => ToolArchive.FromSums($"{sha256}  a.tar.gz\n", "b.zip"));
    }

    [Fact]
    public void Plain_http_is_refused_except_on_loopback_in_tests()
    {
        var strict = Config() with { AllowLoopbackHttp = false };
        Assert.Throws<ToolException>(() => ToolArchive.CheckUrl("http://127.0.0.1/x", strict));
        Assert.Throws<ToolException>(() => ToolArchive.CheckUrl("http://example.com/x", Config()));
        Assert.Throws<ToolException>(() => ToolArchive.CheckUrl("file:///etc/passwd", Config()));
        ToolArchive.CheckUrl("https://example.com/x", strict);
    }
}

/// <summary>The four calls on the real runner app (no tmux needed), with the key.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class ToolsApiTests : IAsyncLifetime
{
    const string Key = "test-key-not-real";
    readonly string _root = Directory.CreateTempSubdirectory("runner-tools-api-").FullName;
    readonly StubVendor _vendor = new();
    WebApplication _app = null!;
    HttpClient _http = null!;

    public async ValueTask InitializeAsync()
    {
        var cfg = new RunnerConfig(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Key))).ToLowerInvariant(),
            Path.Combine(_root, "p"), Path.Combine(_root, "state"), Path.Combine(_root, "a"), "127.0.0.1:0", "claude", Guid.NewGuid().ToString("N")[..8]);
        var tools = new ToolsConfig(Path.Combine(_root, "tools"), cfg.StateDir, TimeSpan.FromHours(3.5), ["/bin/true"], GithubApi: _vendor.Url, AllowLoopbackHttp: true);
        _app = RunnerApp.Build(cfg, "'/bin/true'", "http://127.0.0.1:0", tools);
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
        _http.DefaultRequestHeaders.Authorization = new("Bearer", Key);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _vendor.DisposeAsync();
        _http.Dispose();
        Directory.Delete(_root, true);
    }

    static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");
    static async Task<JsonElement> J(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [Fact]
    public async Task The_tool_calls_need_the_key()
    {
        using var anon = new HttpClient { BaseAddress = _http.BaseAddress };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/v1/tools")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync("/v1/tools/gh/update", Body("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync("/v1/tools/gh/auto", Body("""{"on":false}"""))).StatusCode);
    }

    [Fact]
    public async Task List_update_auto_and_rollback_work_over_http()
    {
        var list = await J(await _http.GetAsync("/v1/tools"));
        Assert.Equal(5, list.GetProperty("tools").GetArrayLength());

        var r = await _http.PostAsync("/v1/tools/gh/update", Body("{}"));
        Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);
        string? version = null;
        for (var i = 0; i < 100 && version is null; i++)
        {
            await Task.Delay(100);
            var gh = (await J(await _http.GetAsync("/v1/tools"))).GetProperty("tools").EnumerateArray().First(t => t.GetProperty("name").GetString() == "gh");
            if (!gh.GetProperty("updating").GetBoolean()) version = gh.GetProperty("version").GetString();
        }
        Assert.Equal("1.0.0", version);

        _vendor.Version = "2.0.0";
        await _http.PostAsync("/v1/tools/gh/update", Body("{}"));
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(100);
            if ((await J(await _http.GetAsync("/v1/tools"))).GetProperty("tools").EnumerateArray().First(t => t.GetProperty("name").GetString() == "gh").GetProperty("version").GetString() == "2.0.0") break;
        }
        var back = await J(await _http.PostAsync("/v1/tools/gh/rollback", Body("{}")));
        Assert.Equal("1.0.0", back.GetProperty("version").GetString());

        var auto = await J(await _http.PostAsync("/v1/tools/gh/auto", Body("""{"on":false}""")));
        Assert.False(auto.GetProperty("automatic").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsync("/v1/tools/gh/auto", Body("""{"x":1}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsync("/v1/tools/nope/update", Body("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _http.PostAsync("/v1/tools/codex/rollback", Body("{}"))).StatusCode);
    }
}
