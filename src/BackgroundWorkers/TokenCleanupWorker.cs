#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.BackgroundWorkers;

using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Security;

/// <summary>
/// Background worker that periodically removes expired tokens from storage.
/// Prevents unlimited growth of the database with stale token records.
/// Typically runs once per hour but can be configured via dependency injection.
/// </summary>
public sealed class TokenCleanupWorker : BackgroundService
{
    private static readonly TimeSpan DefaultCleanupInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(5);

    private readonly ILogger<TokenCleanupWorker> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly IRevokedTokenStore _revokedTokenStore;
    private readonly TimeSpan _startupDelay;
    private readonly TimeSpan _cleanupInterval;

    /// <summary>
    /// Initializes a new instance of the <see cref="TokenCleanupWorker"/> class.
    /// </summary>
    /// <param name="logger">Logger used to report cleanup progress and errors.</param>
    /// <param name="serviceProvider">Provider used to create scopes for repository access.</param>
    /// <param name="revokedTokenStore">Store whose expired revocation entries are purged.</param>
    public TokenCleanupWorker(
        ILogger<TokenCleanupWorker> logger,
        IServiceProvider serviceProvider,
        IRevokedTokenStore revokedTokenStore)
        : this(logger, serviceProvider, revokedTokenStore, StartupDelay, DefaultCleanupInterval)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TokenCleanupWorker"/> class with custom timing, for tests.
    /// </summary>
    /// <param name="logger">Logger used to report cleanup progress and errors.</param>
    /// <param name="serviceProvider">Provider used to create scopes for repository access.</param>
    /// <param name="revokedTokenStore">Store whose expired revocation entries are purged.</param>
    /// <param name="startupDelay">Delay before the first cleanup pass; zero starts immediately.</param>
    /// <param name="cleanupInterval">Delay between the end of one cleanup pass and the start of the next.</param>
    internal TokenCleanupWorker(
        ILogger<TokenCleanupWorker> logger,
        IServiceProvider serviceProvider,
        IRevokedTokenStore revokedTokenStore,
        TimeSpan startupDelay,
        TimeSpan cleanupInterval)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(serviceProvider);
        ArgumentNullException.ThrowIfNull(revokedTokenStore);

        _logger = logger;
        _serviceProvider = serviceProvider;
        _revokedTokenStore = revokedTokenStore;
        _startupDelay = startupDelay;
        _cleanupInterval = cleanupInterval;
    }

    /// <summary>
    /// Runs the cleanup loop until the host shuts down, removing expired tokens and grants each hour.
    /// </summary>
    /// <param name="stoppingToken">Token signalled when the host is shutting down.</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Token cleanup worker started");

        // Initial delay to allow server startup
        await Task.Delay(_startupDelay, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CleanupExpiredTokensAsync(stoppingToken);
                await CleanupExpiredGrantsAsync(stoppingToken);
                await _revokedTokenStore.PurgeExpiredAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during token cleanup");
            }

            try
            {
                await Task.Delay(_cleanupInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // Server is shutting down
                break;
            }
        }

        _logger.LogInformation("Token cleanup worker stopped");
    }

    private async Task CleanupExpiredTokensAsync(CancellationToken cancellationToken)
    {
        using (var scope = _serviceProvider.CreateScope())
        {
            var refreshTokenRepo = scope.ServiceProvider.GetRequiredService<IRefreshTokenRepository>();

            _logger.LogInformation("Starting cleanup of expired refresh tokens");

            await refreshTokenRepo.DeleteExpiredAsync(cancellationToken);

            _logger.LogInformation("Completed cleanup of expired refresh tokens");
        }
    }

    private async Task CleanupExpiredGrantsAsync(CancellationToken cancellationToken)
    {
        using (var scope = _serviceProvider.CreateScope())
        {
            var grantRepo = scope.ServiceProvider.GetRequiredService<IAuthorizationGrantRepository>();

            _logger.LogInformation("Starting cleanup of expired authorization grants");

            await grantRepo.DeleteExpiredAsync(cancellationToken);

            _logger.LogInformation("Completed cleanup of expired authorization grants");
        }
    }
}
