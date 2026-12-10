#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Data.Repositories;

using System.Collections.Concurrent;
using DotnetAuthServer.Domain.Entities;

/// <summary>
/// Repository for AuthorizationGrant entity operations
/// </summary>
public interface IAuthorizationGrantRepository : IRepository<AuthorizationGrant, string>
{
    /// <summary>
    /// Gets a grant by authorization code
    /// </summary>
    Task<AuthorizationGrant?> GetByCodeAsync(string code, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets all grants for a specific user
    /// </summary>
    Task<IEnumerable<AuthorizationGrant>> GetByUserIdAsync(string userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets all grants for a specific client
    /// </summary>
    Task<IEnumerable<AuthorizationGrant>> GetByClientIdAsync(string clientId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes expired grants
    /// </summary>
    Task DeleteExpiredAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically marks the grant as used. Returns true only for the single caller that flips it;
    /// returns false, changing nothing, if the grant is unknown, already used, revoked or expired.
    /// </summary>
    Task<bool> TryMarkAsUsedAsync(string grantId, CancellationToken cancellationToken = default);
}

/// <summary>
/// In-memory implementation of authorization grant repository
/// </summary>
public sealed class AuthorizationGrantRepository : IAuthorizationGrantRepository
{
    private readonly ConcurrentDictionary<string, AuthorizationGrant> _grants = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _redeemLock = new();

    /// <summary>
    /// Gets an authorization grant by its ID, or null if it does not exist.
    /// </summary>
    public async Task<AuthorizationGrant?> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        return await Task.FromResult(_grants.TryGetValue(id, out var grant) ? grant : null);
    }

    /// <summary>
    /// Gets all authorization grants.
    /// </summary>
    public async Task<IEnumerable<AuthorizationGrant>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        return await Task.FromResult(_grants.Values.ToList());
    }

    /// <summary>
    /// Adds a new authorization grant; throws if a grant with the same ID already exists.
    /// </summary>
    public async Task<AuthorizationGrant> CreateAsync(AuthorizationGrant entity, CancellationToken cancellationToken = default)
    {
        if (!_grants.TryAdd(entity.GrantId, entity))
            throw new InvalidOperationException($"Grant with ID {entity.GrantId} already exists");
        return await Task.FromResult(entity);
    }

    /// <summary>
    /// Replaces an existing authorization grant; throws if it does not exist.
    /// </summary>
    public async Task<AuthorizationGrant> UpdateAsync(AuthorizationGrant entity, CancellationToken cancellationToken = default)
    {
        if (!_grants.ContainsKey(entity.GrantId))
            throw new InvalidOperationException($"Grant with ID {entity.GrantId} not found");

        _grants[entity.GrantId] = entity;
        return await Task.FromResult(entity);
    }

    /// <summary>
    /// Deletes the specified authorization grant.
    /// </summary>
    public async Task DeleteAsync(AuthorizationGrant entity, CancellationToken cancellationToken = default)
    {
        await DeleteByIdAsync(entity.GrantId, cancellationToken);
    }

    /// <summary>
    /// Deletes the authorization grant with the given ID, if present.
    /// </summary>
    public Task DeleteByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        _grants.TryRemove(id, out _);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Checks whether an authorization grant with the given ID exists.
    /// </summary>
    public async Task<bool> ExistsAsync(string id, CancellationToken cancellationToken = default)
    {
        return await Task.FromResult(_grants.ContainsKey(id));
    }

    /// <summary>
    /// Gets the grant with the given authorization code, or null if none matches.
    /// </summary>
    public async Task<AuthorizationGrant?> GetByCodeAsync(string code, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(code))
            throw new ArgumentException("Code cannot be null or empty", nameof(code));
        var grant = _grants.Values.FirstOrDefault(g =>
            g.Code.Equals(code, StringComparison.Ordinal));
        return await Task.FromResult(grant);
    }

    /// <summary>
    /// Atomically marks the grant as used. The check and the flip run under one lock, so of several
    /// concurrent callers exactly one gets true. Returns false if the grant is unknown or no longer valid.
    /// </summary>
    public Task<bool> TryMarkAsUsedAsync(string grantId, CancellationToken cancellationToken = default)
    {
        lock (_redeemLock)
        {
            if (!_grants.TryGetValue(grantId, out var grant) || !grant.IsValid())
                return Task.FromResult(false);

            grant.MarkAsUsed();
            return Task.FromResult(true);
        }
    }

    /// <summary>
    /// Gets all grants issued to the specified user.
    /// </summary>
    public async Task<IEnumerable<AuthorizationGrant>> GetByUserIdAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(userId))
            throw new ArgumentException("User ID cannot be null or empty", nameof(userId));
        var grants = _grants.Values.Where(g =>
            g.UserId.Equals(userId, StringComparison.OrdinalIgnoreCase)).ToList();
        return await Task.FromResult(grants);
    }

    /// <summary>
    /// Gets all grants issued to the specified client.
    /// </summary>
    public async Task<IEnumerable<AuthorizationGrant>> GetByClientIdAsync(string clientId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(clientId))
            throw new ArgumentException("Client ID cannot be null or empty", nameof(clientId));
        var grants = _grants.Values.Where(g =>
            g.ClientId.Equals(clientId, StringComparison.OrdinalIgnoreCase)).ToList();
        return await Task.FromResult(grants);
    }

    /// <summary>
    /// Deletes all grants that have expired.
    /// </summary>
    public Task DeleteExpiredAsync(CancellationToken cancellationToken = default)
    {
        var expiredIds = _grants.Values
            .Where(g => g.IsExpired())
            .Select(g => g.GrantId)
            .ToList();

        foreach (var id in expiredIds)
        {
            _grants.TryRemove(id, out _);
        }

        return Task.CompletedTask;
    }
}