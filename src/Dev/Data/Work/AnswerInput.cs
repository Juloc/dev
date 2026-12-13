using Base.Core;

namespace Dev.Work;

/// <summary>The answer of the owner to one open question of a session: a choice or a free text. The runner checks again; this check shows every wrong field at once (FORM-02).</summary>
public sealed record AnswerInput(Guid Session, string? QuestionId, string? Choice, string? Text)
{
    public const int MaxId = 32, MaxChoice = 120, MaxText = 2000;

    public (AnswerInput Clean, Error? Error) Check()
    {
        var v = new Validator();
        var id = v.Text("questionId", QuestionId, MaxId);
        if (id.Length > 0 && !id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_')) v.Fail("questionId", Validator.NotValid);
        var choice = v.OptionalText("choice", Choice, MaxChoice);
        var text = v.OptionalText("text", Text, MaxText, multiline: true);
        if (choice.Length == 0 && text.Length == 0) v.Fail("text", Validator.Required);
        if (Session == Guid.Empty) v.Fail("session", Validator.Required);
        return (new AnswerInput(Session, id, choice.Length > 0 ? choice : null, text.Length > 0 ? text : null), v.Error);
    }
}
