using System.Security.Cryptography;
using System.Text;

namespace Dev.Runner;

/// <summary>Checks the bearer key against the stored SHA-256: both sides are hashed, then compared in constant time.</summary>
public static class KeyCheck
{
    public static bool Matches(string? authorizationHeader, string expectedHexSha256)
    {
        const string prefix = "Bearer ";
        if (authorizationHeader is null || !authorizationHeader.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var key = authorizationHeader[prefix.Length..];
        var got = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        byte[] want;
        try { want = Convert.FromHexString(expectedHexSha256); }
        catch (FormatException) { return false; }
        return CryptographicOperations.FixedTimeEquals(got, want);
    }
}
