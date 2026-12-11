#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Security;

using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Store that tracks revoked token identifiers (JTI claims) and refresh token families.
/// Implementations must be thread-safe. The methods are asynchronous so that I/O-bound
/// backends (SQL, Redis) can replace the in-memory default without sync-over-async.
/// </summary>
public interface IRevokedTokenStore
{
    /// <summary>
    /// Registers a newly-issued token (access or refresh) with its family identifier.
    /// The token is not revoked; it is merely tracked so that a family-wide revocation
    /// can be performed later if a reused refresh token is detected.
    /// </summary>
    /// <param name="jti">The JWT ID of the token.</param>
    /// <param name="expiresAt">The UTC expiry time of the token.</param>
    /// <param name="familyId">The identifier that groups related refresh tokens.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="jti"/> or <paramref name="familyId"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="jti"/> or <paramref name="familyId"/> is empty.</exception>
    Task RegisterTokenAsync(string jti, DateTime expiresAt, string familyId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes a token identified by its <c>jti</c>. The token is added to the revoked set
    /// and its family identifier is retained for possible family-wide revocation.
    /// </summary>
    /// <param name="jti">The JWT ID to revoke.</param>
    /// <param name="tokenExpiresAt">The UTC expiry time of the original token.</param>
    /// <param name="familyId">The family identifier of the token.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="jti"/> or <paramref name="familyId"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="jti"/> or <paramref name="familyId"/> is empty.</exception>
    Task RevokeAsync(string jti, DateTime tokenExpiresAt, string familyId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes a token without recording a family identifier, so it cannot take part
    /// in a later family-wide revocation.
    /// </summary>
    /// <param name="jti">The JWT ID to revoke.</param>
    /// <param name="tokenExpiresAt">The UTC expiry time of the original token.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="jti"/> is <c>null</c>.</exception>
    Task RevokeAsync(string jti, DateTime tokenExpiresAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes every token that belongs to the specified family.
    /// This is used when a refresh token is presented that has already been revoked,
    /// indicating a possible theft; the whole family is then invalidated.
    /// </summary>
    /// <param name="familyId">The family identifier to revoke.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="familyId"/> is <c>null</c>.</exception>
    Task RevokeFamilyAsync(string familyId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Determines whether a token has been revoked and its revocation entry has not yet expired.
    /// </summary>
    /// <param name="jti">The JWT ID to check.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns><c>true</c> if the token is revoked and not yet expired; otherwise <c>false</c>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="jti"/> is <c>null</c>.</exception>
    Task<bool> IsRevokedAsync(string jti, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes all entries whose original tokens have already expired.
    /// Called periodically by background workers.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    Task PurgeExpiredAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes all entries whose original tokens have expired relative to the supplied time.
    /// </summary>
    /// <param name="now">The current UTC time to use for comparison.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    Task RemoveExpiredAsync(DateTime now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the number of revoked tokens currently held by the store.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The count of revoked tokens, including entries that have not yet been purged.</returns>
    Task<int> GetCountAsync(CancellationToken cancellationToken = default);
}
