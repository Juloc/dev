using System.Text.RegularExpressions;

namespace Dev.Runner;

/// <summary>rule_lookup and kit_lookup: read-only, from the project's own base/ copy. The input is checked first; the files are fixed names or names read from the folder, so no path can leave base/.</summary>
public static partial class Lookups
{
    public const int MaxLines = 60, MaxIndexLines = 20, MaxLineLength = 600;

    [GeneratedRegex("^[A-Z]{2,6}-[0-9]{2,3}$")]
    private static partial Regex RuleId();

    [GeneratedRegex("^[A-Za-z]{2,40}$")]
    private static partial Regex PartName();

    static ApiException Bad(string m) => new(400, "invalid_input", m);
    static ApiException Missing(string m) => new(404, "not_found", m);

    /// <summary>A file directly or deeper inside base/, only when neither it nor base/ nor a folder on the way is a link.</summary>
    static string? File_(string projectDir, params string[] rel)
    {
        var baseDir = Path.GetFullPath(Path.Combine(projectDir, "base"));
        var path = baseDir;
        if (new DirectoryInfo(baseDir).LinkTarget is not null) return null;
        for (var i = 0; i < rel.Length; i++)
        {
            path = Path.Combine(path, rel[i]);
            FileSystemInfo info = i == rel.Length - 1 ? new FileInfo(path) : new DirectoryInfo(path);
            if (!info.Exists || info.LinkTarget is not null) return null;
        }
        var full = Path.GetFullPath(path);
        return full.StartsWith(baseDir + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : null;
    }

    /// <summary>True when base/ and every folder of the path below it is a real folder (no link).</summary>
    static bool NoLinks(string projectDir, params string[] rel)
    {
        var path = Path.GetFullPath(Path.Combine(projectDir, "base"));
        if (new DirectoryInfo(path).LinkTarget is not null) return false;
        foreach (var r in rel)
        {
            path = Path.Combine(path, r);
            var d = new DirectoryInfo(path);
            if (!d.Exists || d.LinkTarget is not null) return false;
        }
        return true;
    }

    static string Cut(string s) => s.Length <= MaxLineLength ? s : s[..MaxLineLength];

    public static string Rule(string projectDir, string? id)
    {
        if (id is null || !RuleId().IsMatch(id)) throw Bad("the rule id must look like AUTH-03");
        var index = File_(projectDir, "RULES-INDEX.md");
        var rules = File_(projectDir, "RULES.md");
        if (index is null || rules is null) throw Missing("this project has no base/ rules");
        var head = File.ReadLines(index).FirstOrDefault(l => l.StartsWith($"- {id} ", StringComparison.Ordinal));
        var all = File.ReadLines(rules).ToList();
        var at = all.FindIndex(l => l.Contains($"**{id} ", StringComparison.Ordinal));
        if (head is null && at < 0) throw Missing($"no rule {id}");
        var lines = new List<string>();
        if (head is not null) lines.Add(Cut(head));
        if (at >= 0)
        {
            lines.Add("");
            for (var i = at; i < all.Count && lines.Count < MaxLines; i++)
            {
                if (i > at && (all[i].Trim().Length == 0 || all[i].StartsWith("- ", StringComparison.Ordinal) || all[i].StartsWith('#'))) break;
                lines.Add(Cut(all[i]));
            }
        }
        return string.Join('\n', lines);
    }

    public static string Kit(string projectDir, string? part)
    {
        if (part is null || !PartName().IsMatch(part)) throw Bad("the part must be letters only, such as Chips");
        var contents = File_(projectDir, "GUIDE-CONTENTS.md");
        var components = Path.Combine(Path.GetFullPath(projectDir), "base", "src", "Base.Ui", "Components");
        var lines = new List<string>();
        if (contents is not null)
            lines.AddRange(File.ReadLines(contents).Where(l => l.Contains(part, StringComparison.OrdinalIgnoreCase)).Take(MaxIndexLines).Select(Cut));
        var dirName = Directory.Exists(components) && NoLinks(projectDir, "src", "Base.Ui", "Components")
            ? Directory.EnumerateDirectories(components).Select(Path.GetFileName).FirstOrDefault(n => string.Equals(n, part, StringComparison.OrdinalIgnoreCase))
            : null;
        if (dirName is not null)
        {
            var doc = new List<string>();
            foreach (var name in Directory.EnumerateFiles(Path.Combine(components, dirName), "*.cs").Select(Path.GetFileName).Order(StringComparer.Ordinal))
            {
                var f = File_(projectDir, "src", "Base.Ui", "Components", dirName, name!);
                if (f is null) continue;
                doc.AddRange(File.ReadLines(f).Select(l => l.Trim()).Where(l => l.StartsWith("///", StringComparison.Ordinal)).Select(Cut));
            }
            if (doc.Count > 0) { if (lines.Count > 0) lines.Add(""); lines.AddRange(doc); }
        }
        if (lines.Count == 0) throw Missing($"nothing found for {part}");
        return string.Join('\n', lines.Take(MaxLines));
    }
}
