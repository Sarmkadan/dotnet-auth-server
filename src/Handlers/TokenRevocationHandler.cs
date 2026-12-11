#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Handlers;

using System.IdentityModel.Tokens.Jwt;
using Microsoft.IdentityModel.Tokens;
using DotnetAuthServer.Configuration;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Domain.Entities;
using DotnetAuthServer.Security;

/// <summary>
/// Handler for OAuth2 token revocation (RFC 7009).
/// Allows clients to revoke tokens they no longer need.
/// Marks refresh tokens revoked (with their rotated descendants) and blacklists access token jti values.
/// Important for logout flows and compromised token recovery.
/// </summary>
public sealed class TokenRevocationHandler
{
    private readonly IRefreshTokenRepository _refreshTokenRepository;
    private readonly IAuthorizationGrantRepository _grantRepository;
    private readonly IRevokedTokenStore _revokedTokenStore;
    private readonly AuthServerOptions _options;
    private readonly ILogger<TokenRevocationHandler> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="TokenRevocationHandler"/> class.
    /// </summary>
    /// <param name="refreshTokenRepository">Repository used to find and revoke refresh tokens.</param>
    /// <param name="grantRepository">Repository used to find and revoke authorization grants.</param>
    /// <param name="revokedTokenStore">Store that records revoked access tokens.</param>
    /// <param name="options">Server options.</param>
    /// <param name="logger">Logger used to record revocation activity.</param>
    public TokenRevocationHandler(
        IRefreshTokenRepository refreshTokenRepository,
        IAuthorizationGrantRepository grantRepository,
        IRevokedTokenStore revokedTokenStore,
        AuthServerOptions options,
        ILogger<TokenRevocationHandler> logger)
    {
        _refreshTokenRepository = refreshTokenRepository;
        _grantRepository = grantRepository;
        _revokedTokenStore = revokedTokenStore;
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// Revokes a token (typically a refresh token). A refresh token is kept in storage as revoked, and every live
    /// token of its family is revoked with it.
    /// Returns success regardless of token existence to prevent information disclosure.
    /// Per RFC 7009, servers MUST respond with 200 OK even for invalid tokens.
    /// </summary>
    /// <param name="token">The token to revoke. Missing or blank values succeed without effect.</param>
    /// <param name="tokenTypeHint">Optional hint about the token type; not used to choose the lookup order.</param>
    /// <param name="cancellationToken">Token used to cancel the repository calls.</param>
    /// <param name="requestingClientId">
    /// The authenticated client making the request. When set, a refresh token issued to a different client is left
    /// untouched and the call still reports success (RFC 7009 section 2.1). When <see langword="null"/>, no ownership check is made.
    /// </param>
    public async Task<RevocationResult> RevokeTokenAsync(
        string? token,
        string? tokenTypeHint,
        CancellationToken cancellationToken = default,
        string? requestingClientId = null)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            _logger.LogWarning("Revocation request with missing token");
            return new RevocationResult { Success = true }; // Return success per spec
        }

        try
        {
            // Hash the token to match how it's stored
            var tokenHash = HashToken(token);

            // Try to revoke as refresh token first
            var refreshToken = await _refreshTokenRepository.GetByTokenHashAsync(tokenHash, cancellationToken);
            if (refreshToken is not null)
            {
                if (requestingClientId is not null &&
                    !string.Equals(refreshToken.ClientId, requestingClientId, StringComparison.Ordinal))
                {
                    _logger.LogWarning("Refresh token revocation refused: token was not issued to the requesting client");
                    return new RevocationResult { Success = true, Revoked = false };
                }

                // A token already revoked by rotation keeps its reason so that presenting it later is still detected as reuse.
                if (!refreshToken.IsRevoked)
                {
                    refreshToken.Revoke(RefreshToken.RevocationEndpointRevocationReason);
                    await _refreshTokenRepository.UpdateAsync(refreshToken, cancellationToken);
                }

                // RFC 7009 section 2.1: the tokens of the same grant (rotated descendants) are revoked too.
                await _refreshTokenRepository.RevokeFamilyAsync(
                    refreshToken.FamilyId, RefreshToken.RevocationEndpointRevocationReason, cancellationToken);
                _logger.LogInformation("Refresh token revoked successfully");
                return new RevocationResult { Success = true, Revoked = true };
            }

            // Try to revoke as an access token by extracting and blacklisting its jti
            if (TryExtractJti(token, out var jti, out var tokenExpiry))
            {
                await _revokedTokenStore.RevokeAsync(jti!, tokenExpiry, cancellationToken);
                _logger.LogInformation("Access token (jti={Jti}) added to revocation list", jti);
                return new RevocationResult { Success = true, Revoked = true };
            }

            // Token type hint was incorrect or token not found
            _logger.LogDebug("Token revocation requested for unknown token (possible already revoked)");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during token revocation");
            // Return success anyway to prevent token enumeration attacks
        }

        return new RevocationResult { Success = true, Revoked = false };
    }

    /// <summary>
    /// Revokes all tokens issued to a specific user (logout operation).
    /// Used when user password changes or account is compromised.
    /// </summary>
    public async Task<RevocationResult> RevokeUserTokensAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return new RevocationResult { Success = false, Error = "User ID required" };

        try
        {
            await _refreshTokenRepository.RevokeAllUserTokensAsync(
                userId, "All tokens revoked for user", cancellationToken);
            _logger.LogInformation("All refresh tokens revoked for user {UserId}", userId);
            return new RevocationResult { Success = true, Revoked = true };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error revoking all tokens for user {UserId}", userId);
            return new RevocationResult { Success = false, Error = "Internal server error" };
        }
    }

    private static string HashToken(string token)
    {
        using (var sha256 = System.Security.Cryptography.SHA256.Create())
        {
            var hash = sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(token));
            return Convert.ToBase64String(hash);
        }
    }

    /// <summary>
    /// Attempts to parse a JWT and extract its jti and expiry without full signature validation.
    /// Used to blacklist individual access tokens on revocation.
    /// </summary>
    private bool TryExtractJti(string token, out string? jti, out DateTime expiresAt)
    {
        jti = null;
        expiresAt = DateTime.UtcNow;

        try
        {
            var handler = new JwtSecurityTokenHandler();
            if (!handler.CanReadToken(token)) return false;

            var signingKey = SigningKeyIdentity.CreateSigningKey(_options.JwtSigningKey);

            handler.ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = signingKey,
                ValidateIssuer = true,
                ValidIssuer = _options.IssuerUrl,
                ValidateAudience = false,
                ValidateLifetime = false // allow revoking already-expired tokens
            }, out var validatedToken);

            if (validatedToken is JwtSecurityToken jwt)
            {
                jti = jwt.Id;
                expiresAt = jwt.ValidTo;
                return !string.IsNullOrWhiteSpace(jti);
            }
        }
        catch
        {
            // Malformed or untrusted JWT — skip access-token revocation path
        }

        return false;
    }
}

/// <summary>
/// Result of a token revocation operation.
/// </summary>
public sealed class RevocationResult
{
    /// <summary>
    /// Gets or sets a value indicating whether the operation completed without errors.
    /// Per RFC 7009, always true if no authentication error occurred.
    /// </summary>
    public bool Success { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the token was actually found and revoked.
    /// </summary>
    public bool Revoked { get; set; }

    /// <summary>
    /// Gets or sets the error message if operation failed.
    /// </summary>
    public string? Error { get; set; }

    /// <summary>
    /// Returns a string representation of this revocation result.
    /// </summary>
    /// <returns>A string representation of the result.</returns>
    public override string ToString() => $"TokenRevocationHandler {{ Success = {Success}, Revoked = {Revoked}, Error = {Error} }}";

    /// <summary>
    /// Initializes a new instance of the <see cref="RevocationResult"/> class.
    /// </summary>
    public RevocationResult()
    {
        Success = false;
        Revoked = false;
        Error = null;
    }
}
