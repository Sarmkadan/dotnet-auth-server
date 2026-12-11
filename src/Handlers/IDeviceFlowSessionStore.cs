#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Handlers;

using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Store for device flow authorization sessions (RFC 8628). Implementations must be thread-safe
/// and must hold sessions beyond a single request. The methods are asynchronous so that I/O-bound
/// backends (SQL, Redis) can replace the in-memory default without sync-over-async.
/// </summary>
public interface IDeviceFlowSessionStore
{
    /// <summary>
    /// Stores a new device flow session keyed by its device code.
    /// </summary>
    /// <param name="session">The session to store.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="session"/> is <c>null</c>.</exception>
    Task CreateSessionAsync(DeviceFlowSession session, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a device flow session by its device code.
    /// </summary>
    /// <param name="deviceCode">The device code identifying the session.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The session if found; otherwise <c>null</c>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="deviceCode"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="deviceCode"/> is empty.</exception>
    Task<DeviceFlowSession?> GetByDeviceCodeAsync(string deviceCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a device flow session by its user code.
    /// </summary>
    /// <param name="userCode">The normalized user code identifying the session.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The session if found; otherwise <c>null</c>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="userCode"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="userCode"/> is empty.</exception>
    Task<DeviceFlowSession?> GetByUserCodeAsync(string userCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists changes made to a session that is already stored. Does nothing if the
    /// session has been removed in the meantime, so a removed session is never resurrected.
    /// </summary>
    /// <param name="session">The session to persist.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="session"/> is <c>null</c>.</exception>
    Task UpdateSessionAsync(DeviceFlowSession session, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a device flow session by its device code. Returning <c>true</c> only for the
    /// caller that actually removed the session allows single-use redemption under concurrency.
    /// </summary>
    /// <param name="deviceCode">The device code identifying the session to remove.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns><c>true</c> if this call removed the session; <c>false</c> if it was not present.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="deviceCode"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="deviceCode"/> is empty.</exception>
    Task<bool> RemoveSessionAsync(string deviceCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes all device flow sessions whose expiry time has passed.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    Task PurgeExpiredAsync(CancellationToken cancellationToken = default);
}
