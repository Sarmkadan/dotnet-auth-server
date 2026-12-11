#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Security;

using System.Threading;

/// <summary>
/// Interface for a rate limiter that tracks failed login attempts per username and per IP address
/// using a sliding-window counter and temporarily blocks callers that exceed the configured threshold.
/// Implementations should be thread-safe and support async operations for I/O-bound backends.
/// </summary>
public interface ILoginRateLimiter : IDisposable
{
    /// <summary>
    /// Throws <see cref="DotnetAuthServer.Exceptions.AuthServerException"/> (429) if the username or IP is currently
    /// blocked due to too many recent failures.
    /// </summary>
    /// <param name="username">The username to check, or <c>null</c> if not applicable.</param>
    /// <param name="ipAddress">The IP address to check, or <c>null</c> if not applicable.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <exception cref="DotnetAuthServer.Exceptions.AuthServerException">Thrown when the username or IP address is blocked.</exception>
    Task ThrowIfBlockedAsync(string? username, string? ipAddress, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a failed login attempt for the username and/or IP.
    /// </summary>
    /// <param name="username">The username that failed, or <c>null</c> if not applicable.</param>
    /// <param name="ipAddress">The IP address that failed, or <c>null</c> if not applicable.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    Task RecordFailureAsync(string? username, string? ipAddress, CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears the failed-attempt counter for a username after a successful login.
    /// </summary>
    /// <param name="username">The username that succeeded, or <c>null</c> if not applicable.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    Task RecordSuccessAsync(string? username, CancellationToken cancellationToken = default);
}
