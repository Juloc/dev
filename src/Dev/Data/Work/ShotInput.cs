using System.Text.RegularExpressions;
using Base.Core;

namespace Dev.Work;

/// <summary>The input of <see cref="GetShot"/>: the session, the run id from the work view (<c>yyyyMMdd-HHmmss</c>) and the png file name. The runner's client checks both names again; this check shows every wrong field at once (FORM-02).</summary>
public sealed partial record ShotInput(Guid Session, string RunId, string File)
{
    [GeneratedRegex(@"^\d{8}-\d{6}$")] private static partial Regex RunIdRule();
    [GeneratedRegex(@"^[a-z0-9-]+\.png$")] private static partial Regex FileRule();

    public Error? Check()
    {
        var v = new Validator();
        if (Session == Guid.Empty) v.Fail("session", Validator.Required);
        if (string.IsNullOrEmpty(RunId)) v.Fail("runId", Validator.Required); else if (!RunIdRule().IsMatch(RunId)) v.Fail("runId", Validator.NotValid);
        if (string.IsNullOrEmpty(File)) v.Fail("file", Validator.Required); else if (!FileRule().IsMatch(File)) v.Fail("file", Validator.NotValid);
        return v.Error;
    }
}
