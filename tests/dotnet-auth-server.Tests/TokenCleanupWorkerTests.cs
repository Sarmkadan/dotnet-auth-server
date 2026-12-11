#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using DotnetAuthServer.BackgroundWorkers;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Domain.Entities;
using DotnetAuthServer.Security;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

/// <summary>
/// Tests for <see cref="TokenCleanupWorker"/> covering the cleanup loop, its error isolation,
/// and shutdown behaviour. Timing is controlled through the internal constructor so no test waits on real delays.
/// </summary>
public sealed class TokenCleanupWorkerTests
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LongInterval = TimeSpan.FromHours(1);

    [Fact]
    public async Task StartAsync_ZeroStartupDelay_RunsRefreshGrantAndPurgeCleanup()
    {
        // Arrange
        var refreshRepo = new FakeRefreshTokenRepository();
        var grantRepo = new FakeAuthorizationGrantRepository();
        var revokedStore = new Mock<IRevokedTokenStore>();
        var purgeCount = 0;
        revokedStore.Setup(s => s.PurgeExpiredAsync(It.IsAny<CancellationToken>()))
            .Callback(() => Interlocked.Increment(ref purgeCount))
            .Returns(Task.CompletedTask);
        var worker = CreateWorker(refreshRepo, grantRepo, revokedStore.Object, TimeSpan.Zero, LongInterval);

        // Act
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => refreshRepo.DeleteExpiredCalls >= 1 && grantRepo.DeleteExpiredCalls >= 1 && Volatile.Read(ref purgeCount) >= 1);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        // Assert
        refreshRepo.DeleteExpiredCalls.Should().Be(1);
        grantRepo.DeleteExpiredCalls.Should().Be(1);
        Volatile.Read(ref purgeCount).Should().Be(1);
    }

    [Fact]
    public async Task ExecuteAsync_RefreshRepositoryThrows_LoopSurvivesAndLaterPassesStillRun()
    {
        // Arrange
        var refreshRepo = new FakeRefreshTokenRepository { ThrowOnFirstCall = true };
        var grantRepo = new FakeAuthorizationGrantRepository();
        var revokedStore = new Mock<IRevokedTokenStore>();
        var purgeCount = 0;
        revokedStore.Setup(s => s.PurgeExpiredAsync(It.IsAny<CancellationToken>()))
            .Callback(() => Interlocked.Increment(ref purgeCount))
            .Returns(Task.CompletedTask);
        var worker = CreateWorker(refreshRepo, grantRepo, revokedStore.Object, TimeSpan.Zero, PollInterval);

        // Act
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => refreshRepo.DeleteExpiredCalls >= 2 && grantRepo.DeleteExpiredCalls >= 1 && Volatile.Read(ref purgeCount) >= 1);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        // Assert
        refreshRepo.DeleteExpiredCalls.Should().BeGreaterThanOrEqualTo(2, "the loop must keep iterating after a failed pass");
        grantRepo.DeleteExpiredCalls.Should().BeGreaterThanOrEqualTo(1);
        Volatile.Read(ref purgeCount).Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task StopAsync_DuringStartupDelay_CompletesPromptlyWithoutFault()
    {
        // Arrange
        var refreshRepo = new FakeRefreshTokenRepository();
        var grantRepo = new FakeAuthorizationGrantRepository();
        var revokedStore = new Mock<IRevokedTokenStore>();
        var worker = CreateWorker(refreshRepo, grantRepo, revokedStore.Object, LongInterval, LongInterval);
        await worker.StartAsync(CancellationToken.None);
        using var stopTimeout = new CancellationTokenSource(WaitTimeout);
        var stopwatch = Stopwatch.StartNew();

        // Act
        Func<Task> stop = () => worker.StopAsync(stopTimeout.Token);
        await stop.Should().NotThrowAsync();
        stopwatch.Stop();

        // Assert
        stopwatch.Elapsed.Should().BeLessThan(WaitTimeout);
        worker.ExecuteTask.Should().NotBeNull();
        worker.ExecuteTask!.IsCompleted.Should().BeTrue();
        worker.ExecuteTask.IsFaulted.Should().BeFalse();
        refreshRepo.DeleteExpiredCalls.Should().Be(0);
        grantRepo.DeleteExpiredCalls.Should().Be(0);
        revokedStore.Verify(s => s.PurgeExpiredAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteExpiredAsync_CalledDuringLoop_ReceivesStoppingToken()
    {
        // Arrange
        var refreshRepo = new FakeRefreshTokenRepository();
        var grantRepo = new FakeAuthorizationGrantRepository();
        var revokedStore = new Mock<IRevokedTokenStore>();
        revokedStore.Setup(s => s.PurgeExpiredAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var worker = CreateWorker(refreshRepo, grantRepo, revokedStore.Object, TimeSpan.Zero, LongInterval);

        // Act
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => refreshRepo.DeleteExpiredCalls >= 1 && grantRepo.DeleteExpiredCalls >= 1);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        // Assert
        refreshRepo.LastToken.CanBeCanceled.Should().BeTrue();
        grantRepo.LastToken.CanBeCanceled.Should().BeTrue();
        refreshRepo.LastToken.IsCancellationRequested.Should().BeTrue("the token must be the host stopping token, which StopAsync cancels");
        grantRepo.LastToken.IsCancellationRequested.Should().BeTrue();
    }

    private static TokenCleanupWorker CreateWorker(
        IRefreshTokenRepository refreshRepo,
        IAuthorizationGrantRepository grantRepo,
        IRevokedTokenStore revokedStore,
        TimeSpan startupDelay,
        TimeSpan cleanupInterval)
    {
        var services = new ServiceCollection();
        services.AddSingleton(refreshRepo);
        services.AddSingleton(grantRepo);
        var provider = services.BuildServiceProvider();

        return new TokenCleanupWorker(
            NullLogger<TokenCleanupWorker>.Instance,
            provider,
            revokedStore,
            startupDelay,
            cleanupInterval);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(WaitTimeout.TotalSeconds * Stopwatch.Frequency);
        while (!condition())
        {
            if (Stopwatch.GetTimestamp() > deadline)
            {
                throw new TimeoutException("Cleanup pass did not run within the timeout.");
            }

            await Task.Delay(PollInterval);
        }
    }

    private sealed class FakeRefreshTokenRepository : IRefreshTokenRepository
    {
        private int _deleteExpiredCalls;
        private CancellationToken _lastToken;

        public bool ThrowOnFirstCall { get; init; }

        public int DeleteExpiredCalls => Volatile.Read(ref _deleteExpiredCalls);

        public CancellationToken LastToken => _lastToken;

        public Task DeleteExpiredAsync(CancellationToken cancellationToken = default)
        {
            _lastToken = cancellationToken;
            var call = Interlocked.Increment(ref _deleteExpiredCalls);
            if (ThrowOnFirstCall && call == 1)
            {
                throw new InvalidOperationException("Simulated refresh token cleanup failure.");
            }

            return Task.CompletedTask;
        }

        public Task<RefreshToken?> GetByIdAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IEnumerable<RefreshToken>> GetAllAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RefreshToken> CreateAsync(RefreshToken entity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RefreshToken> UpdateAsync(RefreshToken entity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(RefreshToken entity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteByIdAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RefreshToken?> GetByTokenHashAsync(string tokenHash, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IEnumerable<RefreshToken>> GetByUserIdAsync(string userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IEnumerable<RefreshToken>> GetByClientIdAsync(string clientId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IEnumerable<RefreshToken>> GetValidTokensByUserAsync(string userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> TryRevokeAsync(string tokenId, string reason, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RevokeAllUserTokensAsync(string userId, string reason, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> RevokeFamilyAsync(string familyId, string reason, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeAuthorizationGrantRepository : IAuthorizationGrantRepository
    {
        private int _deleteExpiredCalls;
        private CancellationToken _lastToken;

        public int DeleteExpiredCalls => Volatile.Read(ref _deleteExpiredCalls);

        public CancellationToken LastToken => _lastToken;

        public Task DeleteExpiredAsync(CancellationToken cancellationToken = default)
        {
            _lastToken = cancellationToken;
            Interlocked.Increment(ref _deleteExpiredCalls);
            return Task.CompletedTask;
        }

        public Task<AuthorizationGrant?> GetByIdAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IEnumerable<AuthorizationGrant>> GetAllAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AuthorizationGrant> CreateAsync(AuthorizationGrant entity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AuthorizationGrant> UpdateAsync(AuthorizationGrant entity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(AuthorizationGrant entity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteByIdAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AuthorizationGrant?> GetByCodeAsync(string code, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IEnumerable<AuthorizationGrant>> GetByUserIdAsync(string userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IEnumerable<AuthorizationGrant>> GetByClientIdAsync(string clientId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> TryMarkAsUsedAsync(string grantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
