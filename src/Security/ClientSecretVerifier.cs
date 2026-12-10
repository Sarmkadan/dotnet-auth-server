#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Security;

using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Hashes client secrets and verifies presented secrets against the stored hash.
/// The stored format is base64(SHA-256(UTF-8 secret)), unsalted, kept as-is for existing data.
/// </summary>
internal static class ClientSecretVerifier
{
    /// <summary>
    /// Computes the stored representation of a client secret.
    /// </summary>
    /// <param name="secret">The plain-text client secret. Must not be null.</param>
    /// <returns>Base64 of the 32-byte SHA-256 digest of the UTF-8 bytes (44 characters, padded).</returns>
    public static string Hash(string secret)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        return Convert.ToBase64String(digest);
    }

    /// <summary>
    /// Checks a presented secret against the stored hash using a constant-time comparison.
    /// </summary>
    /// <param name="providedSecret">The plain-text secret presented by the client.</param>
    /// <param name="storedHash">The stored hash produced by <see cref="Hash"/>; may be null.</param>
    /// <returns>
    /// <c>true</c> only if the digest of <paramref name="providedSecret"/> equals the decoded <paramref name="storedHash"/>.
    /// Returns <c>false</c> for a null or empty secret, a null or empty hash, or a hash that is not valid base64.
    /// Does not throw for malformed stored values.
    /// </returns>
    public static bool Verify(string providedSecret, string? storedHash)
    {
        if (string.IsNullOrEmpty(providedSecret) || string.IsNullOrEmpty(storedHash))
            return false;

        var storedBytes = new byte[storedHash.Length];
        if (!Convert.TryFromBase64String(storedHash, storedBytes, out var written))
            return false;

        var providedDigest = SHA256.HashData(Encoding.UTF8.GetBytes(providedSecret));
        return CryptographicOperations.FixedTimeEquals(providedDigest, storedBytes.AsSpan(0, written));
    }
}
