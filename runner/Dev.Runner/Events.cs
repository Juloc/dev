using System.Text;
using System.Text.Json;

namespace Dev.Runner;

/// <summary>One line of a session's event file. N is the line number (1-based), set when read.</summary>
public sealed record SessionEvent(int N, string Time, string Event, string? Tool, string Text);

/// <summary>The hook side: reads the hook JSON of Claude Code and appends one short line to the session's file. No network.</summary>
public static class HookRecorder
{
    public const int MaxText = 300;
    public const int MaxToolInput = 200;

    public static string EventFile(string stateDir, Guid id) => Path.Combine(stateDir, "sessions", id.ToString("D") + ".jsonl");

    static string Cut(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.ReplaceLineEndings(" ").Trim();
        return s.Length <= max ? s : s[..max];
    }

    static string? Str(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Builds the line from the hook input. Never the transcript, never a tool input longer than 200 characters.</summary>
    public static string BuildLine(string hookJson, DateTimeOffset now)
    {
        string ev = "Unknown", text = "";
        string? tool = null;
        try
        {
            using var doc = JsonDocument.Parse(hookJson);
            var r = doc.RootElement;
            ev = Cut(Str(r, "hook_event_name"), 40) is { Length: > 0 } e ? e : "Unknown";
            tool = Str(r, "tool_name") is { } t ? Cut(t, 80) : null;
            switch (ev)
            {
                case "Stop":
                    // The Stop input carries no text, only transcript_path (checked in Claude Code 2.1.346: the field
                    // "last_assistant_message" does not exist). The last assistant text is read from the end of that file.
                    // the SDK engine sends the text itself (Stop input of the SDK has last_assistant_message)
                    text = Cut(Str(r, "last_assistant_message") ?? LastAssistantText(Str(r, "transcript_path")), MaxText);
                    break;
                case "SessionEnd":
                    text = Cut(Str(r, "reason"), MaxText);
                    break;
                case "Notification":
                    text = Cut(Str(r, "message"), MaxText);
                    break;
                case "UserPromptSubmit":
                    text = Cut(Str(r, "prompt"), MaxToolInput);
                    break;
                case "PreToolUse" or "PostToolUse":
                    if (r.TryGetProperty("tool_input", out var ti))
                        foreach (var key in new[] { "command", "file_path", "path", "pattern", "url", "description" })
                            if (Str(ti, key) is { Length: > 0 } v) { text = Cut(v, MaxToolInput); break; }
                    break;
            }
        }
        catch (JsonException) { ev = "Unreadable"; }
        return JsonSerializer.Serialize(new { time = now.ToString("O"), @event = ev, tool, text });
    }

    /// <summary>The text of the last assistant message in a transcript (JSONL), read from at most its last 256 KiB.
    /// The transcript's shape is not documented, so anything unexpected gives an empty text, never an error.</summary>
    public static string LastAssistantText(string? transcriptPath)
    {
        try
        {
            if (string.IsNullOrEmpty(transcriptPath) || !Path.IsPathFullyQualified(transcriptPath)
                || !transcriptPath.EndsWith(".jsonl", StringComparison.Ordinal) || !File.Exists(transcriptPath)) return "";
            using var fs = new FileStream(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int Tail = 256 * 1024;
            if (fs.Length > Tail) fs.Seek(-Tail, SeekOrigin.End);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                try
                {
                    using var doc = JsonDocument.Parse(lines[i]);
                    var o = doc.RootElement;
                    if (Str(o, "type") != "assistant" || !o.TryGetProperty("message", out var m)
                        || !m.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) continue;
                    for (var k = content.GetArrayLength() - 1; k >= 0; k--)
                        if (Str(content[k], "type") == "text" && Str(content[k], "text") is { Length: > 0 } t) return t;
                }
                catch (JsonException) { /* the first line of the tail may be cut: skip it */ }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return "";
    }

    /// <summary>Appends one line under a lock (the file is opened without sharing; a busy file is retried a short time).</summary>
    public static void Append(string stateDir, Guid id, string line)
    {
        var path = EventFile(stateDir, id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None);
                fs.Write(bytes);
                return;
            }
            catch (IOException) when (attempt < 40) { Thread.Sleep(50); }
        }
    }

    /// <summary>The entry of "Dev.Runner hook &lt;uuid&gt;". Always returns 0: a failing hook must never block Claude Code.</summary>
    public static int Run(string[] args, TextReader stdin, Func<string, string?> env, TimeProvider? clock = null)
    {
        try
        {
            if (args.Length < 1 || !Guid.TryParse(args[0], out var id) || env("RUNNER_STATE") is not { Length: > 0 } state) return 0;
            var input = stdin.ReadToEnd();
            if (input.Length > 4_000_000) input = input[..4_000_000];
            Append(state, id, BuildLine(input, (clock ?? TimeProvider.System).GetUtcNow()));
        }
        catch (Exception) { }
        return 0;
    }

    public static IReadOnlyList<SessionEvent> Read(string stateDir, Guid id, int after, int max = 200)
    {
        var path = EventFile(stateDir, id);
        var list = new List<SessionEvent>();
        if (!File.Exists(path)) return list;
        string[] lines;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            lines = sr.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (IOException) { return list; }
        for (var i = Math.Max(after, 0); i < lines.Length && list.Count < max; i++)
        {
            try
            {
                using var d = JsonDocument.Parse(lines[i]);
                var r = d.RootElement;
                list.Add(new SessionEvent(i + 1, Str(r, "time") ?? "", Str(r, "event") ?? "", Str(r, "tool"), Str(r, "text") ?? ""));
            }
            catch (JsonException) { }
        }
        return list;
    }
}

/// <summary>The state of a session, derived from its events and from tmux.</summary>
public static class SessionState
{
    public static string Derive(bool stoppedByUs, bool tmuxAlive, IEnumerable<string> eventNames)
    {
        if (stoppedByUs || !tmuxAlive) return "stopped";
        var state = "starting";
        foreach (var e in eventNames)
        {
            switch (e)
            {
                case "SessionEnd": return "stopped";
                case "Notification" or "Stop" or "Werkstatt.ask": state = "waiting"; break;
                case "PreToolUse" or "PostToolUse" or "UserPromptSubmit" or "Werkstatt.answer": state = "running"; break;
            }
        }
        return state;
    }
}
