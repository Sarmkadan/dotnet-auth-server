#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Security;

using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

/// <summary>
/// Single source of truth for the key identifier (<c>kid</c>) of the shared JWT signing key.
/// Issued JWT headers and the JWKS document both use it, so a resource server can match a token to the published key.
/// </summary>
public static class SigningKeyIdentity
{
    private const int KeyIdLength = 16;

    /// <summary>
    /// Derives the key identifier for a signing secret.
    /// </summary>
    /// <param name="signingKey">The shared secret exactly as configured in <c>JwtSigningKey</c>; it is hashed, never returned.</param>
    /// <returns>The first 16 characters of the unpadded base64url SHA-256 of the UTF-8 bytes of <paramref name="signingKey"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="signingKey"/> is <see langword="null"/> or empty.</exception>
    public static string GetKeyId(string signingKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(signingKey);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(signingKey));
        var encoded = Convert.ToBase64String(hash)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        return encoded[..KeyIdLength];
    }

    /// <summary>
    /// Creates the HMAC key used to sign tokens, with <see cref="SecurityKey.KeyId"/> set to <see cref="GetKeyId"/>
    /// so that the signed JWT header carries the matching <c>kid</c>.
    /// </summary>
    /// <param name="signingKey">The shared secret exactly as configured in <c>JwtSigningKey</c>.</param>
    /// <returns>A symmetric key over the UTF-8 bytes of the secret.</returns>
    /// <exception cref="ArgumentException"><paramref name="signingKey"/> is <see langword="null"/> or empty.</exception>
    public static SymmetricSecurityKey CreateSigningKey(string signingKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(signingKey);

        return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey))
        {
            KeyId = GetKeyId(signingKey)
        };
    }
}
