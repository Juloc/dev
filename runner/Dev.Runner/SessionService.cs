using System.Text.Json;

namespace Dev.Runner;

public sealed record SessionMeta(Guid Id, string Project, string Account, string Name, string Tmux, DateTimeOffset Started, bool Stopped);

public sealed record SessionInfo(Guid Id, string Project, string Account, string Name, string State, string Started, string? LastEvent, string LastText);

public sealed record StartRequest(string? Project, string? Account, string? Prompt, string? Name);

/// <summary>Starts and stops the sessions. State lives in files under RUNNER_STATE, so a restart of the runner loses nothing.</summary>
public sealed class SessionService(RunnerConfig config, Tmux tmux, string hookCommandPrefix, TimeProvider clock)
{
    readonly object _gate = new();
    string MetaDir => Path.Combine(config.StateDir, "meta");
    string MetaPath(Guid id) => Path.Combine(MetaDir, id.ToString("D") + ".json");
    string SettingsPath(Guid id) => Path.Combine(config.StateDir, "settings", id.ToString("D") + ".json");

    public IReadOnlyList<string> Accounts() =>
        !Directory.Exists(config.AccountsRoot) ? [] :
        Directory.EnumerateDirectories(config.AccountsRoot).Select(Path.GetFileName).Where(Validation.IsKebab).Select(n => n!).Order().ToList();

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
        var command = $"{hookCommandPrefix} hook {id:D}";
        var hooks = new Dictionary<string, object>();
        foreach (var ev in new[] { "SessionStart", "UserPromptSubmit", "PreToolUse", "PostToolUse", "Notification", "Stop", "SessionEnd" })
            hooks[ev] = new[] { new { hooks = new[] { new { type = "command", command, timeout = 10 } } } };
        return JsonSerializer.Serialize(new { hooks }, new JsonSerializerOptions { WriteIndented = true });
    }

    public static List<string> EngineArgs(Guid id, string name, string settingsPath, string? prompt)
    {
        var a = new List<string> { "--session-id", id.ToString("D"), "--name", name, "--remote-control", "--settings", settingsPath };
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
        Validation.Folder(req.Account, config.AccountsRoot, "invalid_account", "the account");
        var prompt = Validation.Prompt(req.Prompt);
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
            var env = new Dictionary<string, string>
            {
                ["CLAUDE_CONFIG_DIR"] = Path.Combine(config.AccountsRoot, req.Account!),
                ["RUNNER_STATE"] = config.StateDir,
            };
            var args = Tmux.NewSessionArgs(tmuxName, projectDir, env, config.EngineClaude, EngineArgs(id, name, SettingsPath(id), prompt));
            var (code, output) = tmux.Run(args);
            if (code != 0)
            {
                File.Delete(SettingsPath(id));
                throw new ApiException(500, "start_failed", "tmux could not start the session: " + output.Trim());
            }
            var meta = new SessionMeta(id, req.Project!, req.Account!, name, tmuxName, clock.GetUtcNow(), false);
            File.WriteAllText(MetaPath(id), JsonSerializer.Serialize(meta));
            return Info(meta, tmux.Alive());
        }
    }

    public SessionInfo Stop(Guid id)
    {
        lock (_gate)
        {
            var meta = Find(id);
            tmux.Kill(meta.Tmux);
            meta = meta with { Stopped = true };
            File.WriteAllText(MetaPath(id), JsonSerializer.Serialize(meta));
            return Info(meta, tmux.Alive());
        }
    }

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
