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

    /// <summary>
    /// Stores a new address. The stored key was made for the old address, so when the origin changes the key is removed first (it is never sent to another host; the person makes a new one). Returns whether the key was removed.
    /// The key goes first: an interruption in between leaves the old address without a key, never the new address with the old key.
    /// </summary>
    public async Task<bool> ChangeUrlAsync(string url, CancellationToken ct)
    {
        var stored = await store.GetInstanceAsync(ct);
        var drop = !KeepsKey(RunnerSettingRules.TextOf(stored, RunnerSettingRules.Url), url) && RunnerSettingRules.TextOf(stored, RunnerSettingRules.Key) is not null;
        if (drop) await store.SetInstanceAsync(RunnerSettingRules.Key, System.Text.Json.JsonSerializer.Serialize(""), ct);
        await SaveUrlAsync(url, ct);
        return drop;
    }

    /// <summary>Whether a stored key still fits a new address: only when both are the same origin (the addresses are already in their normal form: scheme, host and port).</summary>
    public static bool KeepsKey(string? oldUrl, string newUrl) =>
        !string.IsNullOrEmpty(oldUrl) && !string.IsNullOrEmpty(newUrl) && string.Equals(oldUrl.TrimEnd('/'), newUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    public static Error NotSet() => new(ErrorKind.Unavailable, RunnerCodes.NotSet, "The runner address or key is not set.");
}

public sealed record RunnerState(string? Url, bool HasKey);
