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
    public const decimal MaxBudgetUsd = 1000m;
    public const string DefaultSdkModel = "claude-sonnet-5-5";   // C-20: builds on Sonnet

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

    [GeneratedRegex("^claude-[a-z0-9][a-z0-9.-]{0,62}$")]
    private static partial Regex ModelName();

    /// <summary>The model of an SDK session: null gives the default (Sonnet); anything but a claude model name is refused.</summary>
    public static string Model(string? model)
    {
        if (model is null or "") return DefaultSdkModel;
        if (!ModelName().IsMatch(model)) throw new ApiException(400, "invalid_model", "the model must be a claude model name such as claude-sonnet-5-5");
        return model;
    }

    public static decimal Budget(decimal usd) =>
        usd > 0 && usd <= MaxBudgetUsd ? usd : throw new ApiException(400, "invalid_budget", $"the budget must be above 0 and at most {MaxBudgetUsd} USD");

    /// <summary>True when the path is the folder itself or lies below it (compared as full paths, no ..).</summary>
    public static bool IsInside(string path, string folder)
    {
        var full = Path.GetFullPath(path).TrimEnd('/');
        var root = Path.GetFullPath(folder).TrimEnd('/');
        return full == root || full.StartsWith(root + "/", StringComparison.Ordinal);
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

    // ---- the tools of the MCP server "werkstatt" (docs/RUNNER.md): every value from the agent is checked here ----

    public const int MaxSteps = 30, MaxStepTitle = 120, MaxNote = 300, MaxProgress = 200;
    public const int MaxQuestions = 10, MaxQuestionText = 500, MaxChoices = 8, MaxChoice = 120, MaxAnswer = 2000;
    public static readonly string[] StepStates = ["waiting", "running", "check", "done", "red"];
    public static readonly string[] Modes = ["plain", "technical"];

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,31}$")]
    private static partial Regex Ident();

    static ApiException Bad(string message) => new(400, "invalid_input", message);

    static string Line(string? s, int min, int max, string what)
    {
        if (s is null || s.Trim().Length < min) throw Bad($"{what} is missing");
        s = s.Trim();
        if (s.Length > max) throw Bad($"{what} is longer than {max} characters");
        if (s.Any(c => char.IsControl(c))) throw Bad($"{what} holds a control character");
        return s;
    }

    [GeneratedRegex("^[a-z0-9-]{1,40}$")]
    private static partial Regex AppIdText();

    /// <summary>The id of a store app in an install or update request.</summary>
    public static string AppId(string? app) =>
        app is not null && AppIdText().IsMatch(app) ? app : throw Bad("app must be 1 to 40 characters of a-z, 0-9 and -");

    public static string Id(string? id, string what)
    {
        if (id is null || !Ident().IsMatch(id)) throw Bad($"{what} must be 1 to 32 characters of a-z, 0-9, - and _");
        return id;
    }

    public static IReadOnlyList<PlanStep> Plan(IReadOnlyList<PlanStepInput>? steps)
    {
        if (steps is null || steps.Count == 0) throw Bad("steps is empty");
        if (steps.Count > MaxSteps) throw Bad($"at most {MaxSteps} steps");
        var seen = new HashSet<string>();
        var list = new List<PlanStep>();
        foreach (var s in steps)
        {
            var id = Id(s?.Id, "a step id");
            if (!seen.Add(id)) throw Bad($"the step id {id} is used twice");
            list.Add(new PlanStep(id, Line(s!.Title, 1, MaxStepTitle, "a step title"), "waiting", ""));
        }
        return list;
    }

    public static string StepState(string? state) =>
        state is not null && StepStates.Contains(state) ? state : throw Bad("state must be one of " + string.Join(", ", StepStates));

    /// <summary>A note may be empty; it is one line of at most 300 characters.</summary>
    public static string Note(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return "";
        note = note.ReplaceLineEndings(" ").Trim();
        if (note.Length > MaxNote) throw Bad($"the note is longer than {MaxNote} characters");
        if (note.Any(char.IsControl)) throw Bad("the note holds a control character");
        return note;
    }

    /// <summary>The live line: one line, cut to 200 characters (a longer line is cut, not refused: the agent writes it in passing).</summary>
    public static string Progress(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw Bad("text is missing");
        text = new string(text.ReplaceLineEndings(" ").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (text.Length == 0) throw Bad("text is missing");
        return text.Length <= MaxProgress ? text : text[..MaxProgress];
    }

    public static string Mode(string? mode)
    {
        if (string.IsNullOrEmpty(mode)) return "plain";
        return Modes.Contains(mode) ? mode : throw Bad("mode must be plain or technical");
    }

    public static IReadOnlyList<Question> Questions(IReadOnlyList<QuestionInput>? questions, string mode)
    {
        if (questions is null || questions.Count == 0) throw Bad("questions is empty");
        if (questions.Count > MaxQuestions) throw Bad($"at most {MaxQuestions} questions");
        var seen = new HashSet<string>();
        var list = new List<Question>();
        foreach (var q in questions)
        {
            var id = Id(q?.Id, "a question id");
            if (!seen.Add(id)) throw Bad($"the question id {id} is used twice");
            var choices = (q!.Choices ?? []).ToList();
            if (choices.Count > MaxChoices) throw Bad($"at most {MaxChoices} choices");
            for (var i = 0; i < choices.Count; i++) choices[i] = Line(choices[i], 1, MaxChoice, "a choice");
            if (choices.Distinct().Count() != choices.Count) throw Bad("a choice is given twice");
            var rec = string.IsNullOrEmpty(q.Recommended) ? null : Line(q.Recommended, 1, MaxChoice, "the recommendation");
            if (rec is not null && !choices.Contains(rec)) throw Bad("the recommendation must be one of the choices");
            list.Add(new Question(id, Line(q.Text, 1, MaxQuestionText, "a question text"), choices, rec, mode));
        }
        return list;
    }

    /// <summary>An answer: a chosen choice (must be one of the question's) or free text (1 to 2000 characters, no NUL, not both empty).</summary>
    public static string Answer(Question q, string? choice, string? text)
    {
        if (!string.IsNullOrEmpty(choice))
        {
            if (!q.Choices.Contains(choice)) throw new ApiException(400, "invalid_answer", "the choice is not one of the question's choices");
            return choice;
        }
        if (string.IsNullOrWhiteSpace(text)) throw new ApiException(400, "invalid_answer", "give a choice or a text");
        if (text.Length > MaxAnswer) throw new ApiException(400, "invalid_answer", $"the text is longer than {MaxAnswer} characters");
        if (text.Contains('\0')) throw new ApiException(400, "invalid_answer", "the text holds a NUL character");
        return text.Trim();
    }
}
