using Base.Core;

namespace Dev.Work;

/// <summary>The owner's answer to one install or update request of the agent: confirm (the store service runs) or decline. The runner checks the id again; this check shows every wrong field at once (FORM-02).</summary>
public sealed record SettleRequestInput(Guid Session, string? RequestId, bool Confirm)
{
    public const int MaxId = 32;

    public (SettleRequestInput Clean, Error? Error) Check()
    {
        var v = new Validator();
        var id = v.Text("requestId", RequestId, MaxId);
        if (id.Length > 0 && !id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))) v.Fail("requestId", Validator.NotValid);
        if (Session == Guid.Empty) v.Fail("session", Validator.Required);
        return (new SettleRequestInput(Session, id, Confirm), v.Error);
    }
}

/// <summary>What settling gave: the job of the install or update to follow when the owner confirmed, nothing when he declined.</summary>
public sealed record SettledRequest(string? JobId);
