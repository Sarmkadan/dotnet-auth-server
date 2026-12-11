#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Handlers;

using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// In-memory <see cref="IDeviceFlowSessionStore"/> backed by a <see cref="ConcurrentDictionary{TKey, TValue}"/>.
/// Sessions are kept in process memory, so they are lost on restart and are not shared between instances.
/// Register it as a singleton so that the session created by one request is visible to later polls.
/// </summary>
public sealed class DeviceFlowSessionStore : IDeviceFlowSessionStore
{
    private readonly ConcurrentDictionary<string, DeviceFlowSession> _sessions = new();

    /// <inheritdoc />
    public Task CreateSessionAsync(DeviceFlowSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        _sessions.TryAdd(session.DeviceCode, session);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<DeviceFlowSession?> GetByDeviceCodeAsync(string deviceCode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(deviceCode);

        _sessions.TryGetValue(deviceCode, out var session);
        return Task.FromResult(session);
    }

    /// <inheritdoc />
    public Task<DeviceFlowSession?> GetByUserCodeAsync(string userCode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(userCode);

        var session = _sessions.Values.FirstOrDefault(s => s.UserCode == userCode);
        return Task.FromResult(session);
    }

    /// <inheritdoc />
    public Task UpdateSessionAsync(DeviceFlowSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (_sessions.TryGetValue(session.DeviceCode, out var existing))
        {
            _sessions.TryUpdate(session.DeviceCode, session, existing);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> RemoveSessionAsync(string deviceCode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(deviceCode);

        return Task.FromResult(_sessions.TryRemove(deviceCode, out _));
    }

    /// <inheritdoc />
    public Task PurgeExpiredAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        foreach (var entry in _sessions.Where(kvp => kvp.Value.ExpiresAt < now))
        {
            _sessions.TryRemove(entry.Key, out _);
        }

        return Task.CompletedTask;
    }
}
