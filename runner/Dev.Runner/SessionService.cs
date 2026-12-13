using System.Text.Json;

namespace Dev.Runner;

public sealed record SessionMeta(Guid Id, string Project, string Account, string Name, string Tmux, DateTimeOffset Started, bool Stopped);

public sealed record SessionInfo(Guid Id, string Project, string Account, string Name, string State, string Started, string? LastEvent, string LastText);

public sealed record StartRequest(string? Project, string? Account, string? Prompt, string? Name, string? Model = null);

/// <summary>Starts and stops the sessions. State lives in files under RUNNER_STATE, so a restart of the runner loses nothing.</summary>
public sealed class SessionService(RunnerConfig config, Tmux tmux, string hookCommandPrefix, TimeProvider clock)
{
    readonly object _gate = new();
    public McpTokens Tokens { get; } = new(config.StateDir);
    public WorkRegistry Work { get; } = new(config.StateDir, config.AskWait, clock, id => BuildOf(config, id));
    /// <summary>The address under which a session's claude reaches the MCP endpoint of this runner (always loopback); set by the app once the port is known.</summary>
    public Func<string> McpBaseUrl { get; set; } = () => "http://127.0.0.1:8780";
    /// <summary>The project folder and settings of a session for the build tools; null when the session or its project is unknown.</summary>
    static BuildContext? BuildOf(RunnerConfig config, Guid id)
    {
        try
        {
            var meta = JsonSerializer.Deserialize<SessionMeta>(File.ReadAllText(Path.Combine(config.StateDir, "meta", id.ToString("D") + ".json")));
            return meta is null ? null : new BuildContext(Validation.Folder(meta.Project, config.ProjectsRoot, "invalid_project", "the project"), config.BuildTools, config.ShotTools);
        }
        catch (Exception e) when (e is IOException or JsonException or ApiException or UnauthorizedAccessException) { return null; }
    }

    string SkillsRoot => Path.Combine(config.StateDir, "skillhome");
    string MetaDir => Path.Combine(config.StateDir, "meta");
    string MetaPath(Guid id) => Path.Combine(MetaDir, id.ToString("D") + ".json");
    string SettingsPath(Guid id) => Path.Combine(config.StateDir, "settings", id.ToString("D") + ".json");

    /// <summary>The name of the SDK engine as an account in the list (the API credit). It is offered only while the key file is usable.</summary>
    public const string SdkAccount = "api-guthaben";
    string SdkJobPath(Guid id) => Path.Combine(config.StateDir, "sdk", id.ToString("D") + ".json");

    /// <summary>The key file of the SDK engine is usable: it is named, it is a plain file and its mode is exactly 600 (owner reads and writes, nobody else). The content is never read here.</summary>
    public bool SdkKeyUsable() => SdkKey.Usable(config.AnthropicKeyFile);

    public IReadOnlyList<string> Accounts()
    {
        var list = !Directory.Exists(config.AccountsRoot) ? [] :
            Directory.EnumerateDirectories(config.AccountsRoot).Select(Path.GetFileName).Where(n => Validation.IsKebab(n) && n != SdkAccount).Select(n => n!).Order().ToList();
        if (SdkKeyUsable()) list.Add(SdkAccount);
        return list;
    }

    /// <summary>The kebab-case folders directly under the projects root (links leaving the root are left out), sorted, at most 200.</summary>
    public IReadOnlyList<string> Projects()
    {
        if (!Directory.Exists(config.ProjectsRoot)) return [];
        var list = new List<string>();
        foreach (var dir in Directory.EnumerateDirectories(config.ProjectsRoot))
        {
            var name = Path.GetFileName(dir);
            if (!Validation.IsKebab(name)) continue;
            try { Validation.Folder(name, config.ProjectsRoot, "invalid_project", "the project"); }
            catch (ApiException) { continue; }
            list.Add(name);
        }
        return list.Order(StringComparer.Ordinal).Take(200).ToList();
    }

    /// <summary>The settings file of a session: one command hook per event, each runs "&lt;runner&gt; hook &lt;uuid&gt;".</summary>
    public static string BuildSettings(string hookCommandPrefix, Guid id)
    {
        // the tools of our own MCP server need no question on the page; everything else keeps the normal rules

        var command = $"{hookCommandPrefix} hook {id:D}";
        var hooks = new Dictionary<string, object>();
        foreach (var ev in new[] { "SessionStart", "UserPromptSubmit", "PreToolUse", "PostToolUse", "Notification", "Stop", "SessionEnd" })
            hooks[ev] = new[] { new { hooks = new[] { new { type = "command", command, timeout = 10 } } } };
        return JsonSerializer.Serialize(new { hooks, permissions = new { allow = new[] { "mcp__werkstatt" } } }, new JsonSerializerOptions { WriteIndented = true });
    }

    public static List<string> EngineArgs(Guid id, string name, string settingsPath, string? prompt, string? mcpConfigPath = null, string? addDir = null)
    {
        var a = new List<string> { "--session-id", id.ToString("D"), "--name", name, "--remote-control", "--settings", settingsPath };
        if (mcpConfigPath is not null) { a.Add("--mcp-config"); a.Add(mcpConfigPath); }
        if (addDir is not null) { a.Add("--add-dir"); a.Add(addDir); }
        if (prompt is not null) { a.Add("--"); a.Add(prompt); }
        return a;
    }

    SessionMeta? ReadMeta(string path)
    {
        try { return JsonSerializer.Deserialize<SessionMeta>(File.ReadAllText(path)); }
        catch (Exception e) when (e is IOException or JsonException) { return null; }
    }

    public SessionInfo Start(StartRequest req)
    {
        var projectDir = Validation.Folder(req.Project, config.ProjectsRoot, "invalid_project", "the project");
        var sdk = req.Account == SdkAccount;
        if (sdk) { if (!SdkKeyUsable()) throw new ApiException(400, "invalid_account", "the API credit account is not available (key file missing or its mode is not 600)"); }
        else Validation.Folder(req.Account, config.AccountsRoot, "invalid_account", "the account");
        var prompt = Validation.Prompt(req.Prompt);
        if (sdk && prompt is null) throw new ApiException(400, "invalid_prompt", "a session on the API credit needs a prompt");
        var model = sdk ? Validation.Model(req.Model) : null;
        var name = Validation.Name(req.Name) ?? req.Project!;
        lock (_gate)
        {
            if (List().Count(s => s.State != "stopped") >= config.MaxSessions)
                throw new ApiException(409, "too_many_sessions", $"at most {config.MaxSessions} sessions run at once");
            var id = Guid.NewGuid();
            var tmuxName = Tmux.SessionName(id);
            Directory.CreateDirectory(MetaDir);
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath(id))!);
            File.WriteAllText(SettingsPath(id), BuildSettings(hookCommandPrefix, id));
            var token = Tokens.Issue(id);
            var mcpConfig = Tokens.WriteConfig(id, McpBaseUrl(), token);
            if (sdk) return StartSdk(req, id, tmuxName, projectDir, name, prompt!, model!, mcpConfig);
            var env = new Dictionary<string, string>
            {
                ["CLAUDE_CONFIG_DIR"] = Path.Combine(config.AccountsRoot, req.Account!),
                ["RUNNER_STATE"] = config.StateDir,
                // ask waits for the owner and check_run for the check: the tool call of claude must wait longer than both (milliseconds)
                ["MCP_TOOL_TIMEOUT"] = ((long)(Math.Max(Math.Max(config.AskWait.TotalMilliseconds, config.BuildTools.CheckLimit.TotalMilliseconds), config.ShotTools.Limit.TotalMilliseconds) + 120_000)).ToString(),
            };
            var args = Tmux.NewSessionArgs(tmuxName, projectDir, env, config.EngineClaude, EngineArgs(id, name, SettingsPath(id), prompt, mcpConfig, PrepareSkills()));
            var (code, output) = tmux.Run(args);
            if (code != 0)
            {
                File.Delete(SettingsPath(id));
                File.Delete(mcpConfig);
                Tokens.Revoke(id);
                throw new ApiException(500, "start_failed", "tmux could not start the session: " + output.Trim());
            }
            var meta = new SessionMeta(id, req.Project!, req.Account!, name, tmuxName, clock.GetUtcNow(), false);
            File.WriteAllText(MetaPath(id), JsonSerializer.Serialize(meta));
            return Info(meta, tmux.Alive());
        }
    }

    /// <summary>The SDK engine: "node werkstatt-sdk.mjs &lt;job&gt;" in tmux instead of claude. The job file (mode 600) holds the prompt, the project folder, the model, the paths of the MCP config and the key file, the budget and the hook address; never the key itself.
    /// The tmux arguments hold no secret either: the script reads the key from its file.</summary>
    SessionInfo StartSdk(StartRequest req, Guid id, string tmuxName, string projectDir, string name, string prompt, string model, string mcpConfig)
    {
        var script = Path.Combine(config.SdkDir, SdkJob.ScriptName);
        void Undo() { File.Delete(SettingsPath(id)); File.Delete(mcpConfig); File.Delete(SdkJobPath(id)); Tokens.Revoke(id); }
        if (!File.Exists(script)) { Undo(); throw new ApiException(500, "start_failed", "the SDK engine script is not installed"); }
        var job = SdkJob.Build(prompt, Path.GetFullPath(projectDir), config.ProjectsRoot, model, mcpConfig, PrepareSkills(), config.SdkBudgetUsd,
            McpBaseUrl().TrimEnd('/') + "/hook/" + id.ToString("D"), config.AnthropicKeyFile!);
        Directory.CreateDirectory(Path.GetDirectoryName(SdkJobPath(id))!);
        File.WriteAllBytes(SdkJobPath(id), []);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(SdkJobPath(id), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(SdkJobPath(id), job);
        var env = new Dictionary<string, string> { ["RUNNER_STATE"] = config.StateDir };
        var (code, output) = tmux.Run(Tmux.NewSessionArgs(tmuxName, projectDir, env, config.NodeBinary, [script, SdkJobPath(id)]));
        if (code != 0)
        {
            Undo();
            throw new ApiException(500, "start_failed", "tmux could not start the session: " + output.Trim());
        }
        var meta = new SessionMeta(id, req.Project!, req.Account!, name, tmuxName, clock.GetUtcNow(), false);
        File.WriteAllText(MetaPath(id), JsonSerializer.Serialize(meta));
        return Info(meta, tmux.Alive());
    }

    public SessionInfo Stop(Guid id)
    {
        lock (_gate)
        {
            var meta = Find(id);
            tmux.Kill(meta.Tmux);
            Tokens.Revoke(id);
            try { File.Delete(SdkJobPath(id)); } catch (IOException) { }
            meta = meta with { Stopped = true };
            File.WriteAllText(MetaPath(id), JsonSerializer.Serialize(meta));
            return Info(meta, tmux.Alive());
        }
    }

    /// <summary>The skills folder of the runner, laid out as claude reads it (.claude/skills/&lt;name&gt;/SKILL.md) below the state folder; the session gets it with --add-dir. Null when the runner has no skills.</summary>
    string? PrepareSkills()
    {
        var src = config.SkillsDir ?? Path.Combine(AppContext.BaseDirectory, "skills");
        if (!Directory.Exists(src)) return null;
        var dest = Path.Combine(SkillsRoot, ".claude", "skills");
        foreach (var dir in Directory.EnumerateDirectories(src))
        {
            var name = Path.GetFileName(dir);
            if (!Validation.IsKebab(name)) continue;
            var target = Path.Combine(dest, name);
            Directory.CreateDirectory(target);
            foreach (var file in Directory.EnumerateFiles(dir)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
        }
        return SkillsRoot;
    }

    /// <summary>After a restart: the tokens of the sessions that still run are taken from their config files.</summary>
    public void RestoreTokens() => Tokens.Load(List().Where(s => s.State != "stopped").Select(s => s.Id));

    SessionMeta Find(Guid id) =>
        File.Exists(MetaPath(id)) && ReadMeta(MetaPath(id)) is { } m ? m : throw new ApiException(404, "not_found", "no such session");

    public bool Exists(Guid id) => File.Exists(MetaPath(id));

    public IReadOnlyList<SessionEvent> Events(Guid id, int after)
    {
        Find(id);
        return HookRecorder.Read(config.StateDir, id, after);
    }

    public List<SessionInfo> List()
    {
        if (!Directory.Exists(MetaDir)) return [];
        var alive = tmux.Alive();
        return Directory.EnumerateFiles(MetaDir, "*.json").Select(ReadMeta).OfType<SessionMeta>()
            .OrderByDescending(m => m.Started).Select(m => Info(m, alive)).ToList();
    }

    SessionInfo Info(SessionMeta m, HashSet<string> alive)
    {
        var events = HookRecorder.Read(config.StateDir, m.Id, 0, int.MaxValue);
        var state = SessionState.Derive(m.Stopped, alive.Contains(m.Tmux), events.Select(e => e.Event));
        var last = events.Count > 0 ? events[^1] : null;
        var text = events.LastOrDefault(e => e.Text.Length > 0)?.Text ?? "";
        if (text.Length > HookRecorder.MaxText) text = text[..HookRecorder.MaxText];
        return new SessionInfo(m.Id, m.Project, m.Account, m.Name, state, m.Started.ToString("O"), last?.Time, text);
    }
}

/// <summary>The key file of the SDK engine (RUNNER_ANTHROPIC_KEY_FILE). Only its existence and mode are looked at here; the runner never reads, logs or passes on the key.</summary>
public static class SdkKey
{
    public static bool Usable(string? path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || OperatingSystem.IsWindows()) return false;
            return File.GetUnixFileMode(path) == (UnixFileMode.UserRead | UnixFileMode.UserWrite) && new FileInfo(path).Length > 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

/// <summary>The job file of an SDK session. Pure: every value is checked here, nothing is built from text into a command.</summary>
public static class SdkJob
{
    public const string ScriptName = "werkstatt-sdk.mjs";

    public static string Build(string prompt, string cwd, string projectsRoot, string model, string mcpConfig, string? skillsDir, decimal budgetUsd, string hookUrl, string keyFile)
    {
        if (Validation.Prompt(prompt) is null) throw new ApiException(400, "invalid_prompt", "a session on the API credit needs a prompt");
        if (!Validation.IsInside(cwd, projectsRoot) || cwd.Contains("..")) throw new ApiException(400, "invalid_project", "the project folder is outside the projects root");
        if (!Uri.TryCreate(hookUrl, UriKind.Absolute, out var u) || u.Scheme != "http" || !System.Net.IPAddress.TryParse(u.Host, out var ip) || !System.Net.IPAddress.IsLoopback(ip))
            throw new ApiException(500, "internal", "the hook address must be on this machine");
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["prompt"] = prompt, ["cwd"] = cwd, ["model"] = Validation.Model(model), ["mcpConfig"] = mcpConfig, ["skillsDir"] = skillsDir,
            ["budgetUsd"] = Validation.Budget(budgetUsd), ["hookUrl"] = hookUrl, ["keyFile"] = keyFile,
        }, new JsonSerializerOptions { WriteIndented = true });
    }
}
