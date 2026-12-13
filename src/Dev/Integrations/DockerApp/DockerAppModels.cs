namespace Dev.Integrations.DockerApp;

/// <summary>Where the docker app's install door is and the key for it. The key is only ever put into the Authorization header, and only for <see cref="BaseUrl"/>.</summary>
public sealed record DockerAppAccess(string BaseUrl, string Key)
{
    // never print the key, not even by accident (a log of a record, an exception message)
    public override string ToString() => "DockerAppAccess(" + BaseUrl + ")";
}

/// <summary>One app of the store's catalog as the docker app lists it; <see cref="Blocked"/> is a fixed code or null.</summary>
public sealed record StoreApp(string Id, string Label, string Version, bool Installed, string? Blocked, bool System = false);

public sealed record JobStep(string Key, string State, string? Detail);

/// <summary>A job that waits for a person: the page to answer on is <see cref="AnswerHref"/>, an absolute address on the docker app (never another origin).</summary>
public sealed record JobQuestion(string Key, string AnswerHref);

public sealed record InstallJob(string Id, string Kind, string App, IReadOnlyList<JobStep> Steps, string? Outcome, string? Address, JobQuestion? Question);

/// <summary>The stable codes of a failed call to the docker app (CODE-04, texts <c>err.&lt;code&gt;</c>).</summary>
public static class DockerAppCodes
{
    public const string NotConnected = "dockerapp_not_connected", Offline = "dockerapp_offline", Denied = "dockerapp_denied", Refused = "dockerapp_refused",
        BadAnswer = "dockerapp_bad_answer", TooLarge = "dockerapp_too_large", BadInput = "dockerapp_bad_input",
        NotFound = "dockerapp_not_found", Exists = "dockerapp_exists", NotInstalled = "dockerapp_not_installed", Protected = "dockerapp_protected", SystemApp = "dockerapp_system_app",
        NoVersion = "dockerapp_no_version", Invalid = "dockerapp_invalid", InvalidLink = "dockerapp_invalid_link", NoBackupDir = "dockerapp_no_backup_dir",
        InstallBusy = "dockerapp_install_busy", DbNotConfigured = "dockerapp_db_not_configured", CatalogUnavailable = "dockerapp_catalog_unavailable";
}

/// <summary>An answer of the docker app or why there is none. <see cref="Detail"/> is the door's own short refusal code (kept for the log only, never shown).</summary>
public sealed class DockerAppReply<T>
{
    public T? Value { get; }
    public string? Code { get; }
    public string? Detail { get; }
    public bool Ok => Code is null;

    private DockerAppReply(T? value, string? code, string? detail) { Value = value; Code = code; Detail = detail; }

    public static DockerAppReply<T> Of(T value) => new(value, null, null);
    public static DockerAppReply<T> Fail(string code, string? detail = null) => new(default, code, detail);
}
