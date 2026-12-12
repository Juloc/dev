using System.Text.RegularExpressions;
using Base.Core;

namespace Dev.Sessions;

/// <summary>What the form "New session" sends. The runner checks everything again; this check makes every wrong field show at once (FORM-02).</summary>
public sealed record NewSession(string? Project, string? Account, string? Prompt, string? Name)
{
    public const int MaxPrompt = 8000, MaxName = 80;

    /// <summary>A name of a folder the runner knows: kebab-case, at most 64 characters (the same rule as the runner's).</summary>
    public static bool IsKebab(string? s) => s is { Length: > 0 and <= 64 } && Kebab.IsMatch(s);

    private static readonly Regex Kebab = new("^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>The cleaned input and the problems.</summary>
    public (NewSession Clean, Error? Error) Check()
    {
        var v = new Validator();
        var project = (Project ?? "").Trim();
        var account = (Account ?? "").Trim();
        if (project.Length == 0) v.Fail("project", Validator.Required); else if (!IsKebab(project)) v.Fail("project", Validator.NotValid);
        if (account.Length == 0) v.Fail("account", Validator.Required); else if (!IsKebab(account)) v.Fail("account", Validator.NotValid);
        var prompt = v.OptionalText("prompt", Prompt, MaxPrompt, multiline: true);
        var name = v.OptionalText("name", Name, MaxName);
        return (new NewSession(project, account, prompt, name), v.Error);
    }
}
