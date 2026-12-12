using System.Text.RegularExpressions;

namespace Dev.Runner;

/// <summary>A refusal with a stable code; the page link turns it into {error:{code,message}}.</summary>
public sealed class ApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>The checks of every value that comes from the page (security: nothing reaches a path or a command unchecked).</summary>
public static partial class Validation
{
    public const int MaxPrompt = 8000;
    public const int MaxName = 80;

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex Kebab();

    public static bool IsKebab(string? s) => s is { Length: > 0 and <= 64 } && Kebab().IsMatch(s);

    /// <summary>A single existing folder directly under <paramref name="root"/>; a link may not leave the root.</summary>
    public static string Folder(string? name, string root, string code, string what)
    {
        if (!IsKebab(name)) throw new ApiException(400, code, $"{what} must be a kebab-case name");
        var path = Path.Combine(root, name!);
        var dir = new DirectoryInfo(path);
        if (!dir.Exists) throw new ApiException(400, code, $"{what} does not exist");
        var real = dir.ResolveLinkTarget(true)?.FullName ?? dir.FullName;
        var rootDir = new DirectoryInfo(root);
        var realRoot = rootDir.ResolveLinkTarget(true)?.FullName ?? rootDir.FullName;
        var parent = Path.GetDirectoryName(real.TrimEnd(Path.DirectorySeparatorChar));
        if (parent is null || !string.Equals(parent.TrimEnd(Path.DirectorySeparatorChar), realRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
            throw new ApiException(400, code, $"{what} leaves its root");
        return path;
    }

    public static string? Prompt(string? prompt)
    {
        if (prompt is null or "") return null;
        if (prompt.Length > MaxPrompt) throw new ApiException(400, "invalid_prompt", $"the prompt is longer than {MaxPrompt} characters");
        if (prompt.Contains('\0')) throw new ApiException(400, "invalid_prompt", "the prompt holds a NUL character");
        return prompt;
    }

    public static string? Name(string? name)
    {
        if (name is null or "") return null;
        if (name.Length > MaxName) throw new ApiException(400, "invalid_name", $"the name is longer than {MaxName} characters");
        if (name.Any(char.IsControl)) throw new ApiException(400, "invalid_name", "the name holds a control character");
        return name;
    }
}
