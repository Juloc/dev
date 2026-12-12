using System.Security.Cryptography;
using System.Text;
using Base.Accounts;
using Base.Core;
using Base.Web.Settings;
using Dev.Integrations.Runner;

namespace Dev.Runner;

/// <summary>
/// Finds what a call to the runner needs: the address (a setting) and the key (a setting too, sealed by the <see cref="SecretBox"/> and bound to this purpose, so a copy of the table opens nothing and the value cannot be moved to another place).
/// An Execute service uses it on its own connection (PERF-02: the pages that call such a service declare a budget with the reason). Nothing here makes a network call or writes the key anywhere else.
/// </summary>
public sealed class RunnerLink(SettingsStore store, SecretBox box)
{
    /// <summary>What the sealed key is bound to (the associated data of the box, 16 bytes of a hash).</summary>
    public static readonly Guid Owner = new(SHA256.HashData(Encoding.UTF8.GetBytes("dev:runner-key"))[..16]);

    public async ValueTask<Result<RunnerAccess>> OpenAsync(CancellationToken ct)
    {
        var stored = await store.GetInstanceAsync(ct);
        return From(stored);
    }

    public Result<RunnerAccess> From(IReadOnlyDictionary<string, string> stored)
    {
        var url = RunnerSettingRules.TextOf(stored, RunnerSettingRules.Url);
        var sealedKey = RunnerSettingRules.TextOf(stored, RunnerSettingRules.Key);
        if (url is null || sealedKey is null) return NotSet();
        string? key;
        try { key = box.Decrypt(Convert.FromBase64String(sealedKey), Owner); }
        catch (FormatException) { key = null; }
        return key is null ? NotSet() : new RunnerAccess(url, key);
    }

    /// <summary>What the settings page shows: whether an address and a key are stored (never the key).</summary>
    public async ValueTask<RunnerState> StateAsync(CancellationToken ct)
    {
        var stored = await store.GetInstanceAsync(ct);
        return new RunnerState(RunnerSettingRules.TextOf(stored, RunnerSettingRules.Url), RunnerSettingRules.TextOf(stored, RunnerSettingRules.Key) is not null);
    }

    /// <summary>Seals and stores a new key. The old one stops working at once.</summary>
    public Task SaveKeyAsync(string key, CancellationToken ct) =>
        store.SetInstanceAsync(RunnerSettingRules.Key, System.Text.Json.JsonSerializer.Serialize(Convert.ToBase64String(box.Encrypt(key, Owner))), ct);

    /// <summary>Stores the address (already checked by <see cref="RunnerSettingRules.NormalizeUrl"/>; empty means no runner).</summary>
    public Task SaveUrlAsync(string url, CancellationToken ct) =>
        store.SetInstanceAsync(RunnerSettingRules.Url, System.Text.Json.JsonSerializer.Serialize(url), ct);

    public static Error NotSet() => new(ErrorKind.Unavailable, RunnerCodes.NotSet, "The runner address or key is not set.");
}

public sealed record RunnerState(string? Url, bool HasKey);
