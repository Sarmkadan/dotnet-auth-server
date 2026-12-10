#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// ====================================================================

namespace DotnetAuthServer.Security;

/// <summary>
/// Verifies plain-text passwords against stored password hashes.
/// </summary>
internal static class PasswordVerifier
{
    /// <summary>
    /// Verifies a password against its stored hash.
    /// Accepts bcrypt hashes; falls back to the legacy unsalted SHA-256 format
    /// for accounts created before the bcrypt migration.
    /// Returns <c>false</c> for null, empty or malformed hashes instead of throwing.
    /// </summary>
    /// <param name="password">The plain-text password to check.</param>
    /// <param name="hash">The stored hash to check the password against.</param>
    /// <returns><c>true</c> if the password matches the hash; otherwise <c>false</c>.</returns>
    public static bool Verify(string password, string hash)
    {
        if (string.IsNullOrEmpty(hash))
            return false;

        if (hash.StartsWith("$2", StringComparison.Ordinal))
        {
            try
            {
                return BCrypt.Net.BCrypt.Verify(password, hash);
            }
            catch (BCrypt.Net.SaltParseException)
            {
                return false;
            }
        }

        // Legacy format: base64(SHA256(password)) written by earlier versions.
        var sha256Bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(password));
        var storedBytes = new byte[hash.Length];
        if (!Convert.TryFromBase64String(hash, storedBytes, out var written))
            return false;

        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            sha256Bytes, storedBytes.AsSpan(0, written));
    }
}
