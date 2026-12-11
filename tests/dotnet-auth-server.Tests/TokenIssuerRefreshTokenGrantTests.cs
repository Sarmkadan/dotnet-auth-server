#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// ====================================================================

namespace DotnetAuthServer.Tests;

using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using DotnetAuthServer.Handlers;
using DotnetAuthServer.Configuration;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Domain.Entities;
using DotnetAuthServer.Domain.Models;
using DotnetAuthServer.Exceptions;
using DotnetAuthServer.Security;
using DotnetAuthServer.Services;
using Xunit;

/// <summary>
/// Tests for the refresh token grant in <see cref="TokenIssuer"/>.
/// </summary>
public sealed class TokenIssuerRefreshTokenGrantTests
{
    private const string ClientId = "refresh-client";
    private const string OtherClientId = "other-client";
    private const string UserId = "user-1";
    private const string RefreshTokenValue = "refresh-token-value";

    private readonly Mock<IUserRepository> _userRepositoryMock = new();
    private readonly Mock<IClientRepository> _clientRepositoryMock = new();

    [Fact]
    public async Task RefreshTokenGrant_MissingRefreshToken_ThrowsInvalidRequestWith400()
    {
        // Arrange
        SetupClient(ClientId, isConfidential: false);
        var refreshTokens = new RefreshTokenRepository();
        var issuer = BuildIssuer(refreshTokens);

        // Act
        Func<Task> act = () => issuer.HandleTokenRequestAsync(BuildRequest(refreshToken: null));

        // Assert
        var error = (await act.Should().ThrowAsync<AuthServerException>()).Which;
        error.ErrorCode.Should().Be(Constants.ErrorCodes.InvalidRequest);
        error.StatusCode.Should().Be(400);
    }

    [Fact]
    public async Task RefreshTokenGrant_DifferentClientId_ThrowsInvalidGrantAndKeepsTokenActive()
    {
        // Arrange: the token belongs to ClientId, but another registered client presents it
        SetupClient(ClientId, isConfidential: false);
        SetupClient(OtherClientId, isConfidential: false);
        SetupUser();
        var refreshTokens = new RefreshTokenRepository();
        await refreshTokens.CreateAsync(NewRefreshToken());
        var issuer = BuildIssuer(refreshTokens);

        // Act
        Func<Task> act = () => issuer.HandleTokenRequestAsync(BuildRequest(clientId: OtherClientId));

        // Assert: rejected, and the token is neither rotated nor revoked by the wrong client
        var error = (await act.Should().ThrowAsync<AuthServerException>()).Which;
        error.ErrorCode.Should().Be(Constants.ErrorCodes.InvalidGrant);
        (await refreshTokens.GetByTokenHashAsync(HashToken(RefreshTokenValue)))!.IsRevoked.Should().BeFalse();
    }

    [Fact]
    public async Task RefreshTokenGrant_ParallelRotationOfOneToken_ExactlyOneSucceeds()
    {
        // Arrange
        SetupClient(ClientId, isConfidential: false);
        SetupUser();
        var refreshTokens = new RefreshTokenRepository();
        await refreshTokens.CreateAsync(NewRefreshToken());
        var issuer = BuildIssuer(refreshTokens);
        const int attempts = 16;
        using var startGate = new ManualResetEventSlim(false);

        // Act: release all rotations at once
        var tasks = Enumerable.Range(0, attempts)
            .Select(_ => Task.Run(async () =>
            {
                startGate.Wait();
                try
                {
                    await issuer.HandleTokenRequestAsync(BuildRequest());
                    return true;
                }
                catch (AuthServerException ex) when (ex.ErrorCode == Constants.ErrorCodes.InvalidGrant)
                {
                    return false;
                }
            }))
            .ToArray();
        startGate.Set();
        var outcomes = await Task.WhenAll(tasks);

        // Assert: losers get invalid_grant, never a server error
        outcomes.Count(succeeded => succeeded).Should().Be(1);
    }

    private static string HashToken(string value)
    {
        using var sha256 = SHA256.Create();
        return Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(value)));
    }

    private static RefreshToken NewRefreshToken() => new()
    {
        TokenId = Guid.NewGuid().ToString(),
        TokenHash = HashToken(RefreshTokenValue),
        ClientId = ClientId,
        UserId = UserId,
        GrantedScopes = "openid",
        ExpiresAt = DateTime.UtcNow.AddHours(1)
    };

    private TokenIssuer BuildIssuer(IRefreshTokenRepository refreshTokens)
    {
        var options = new AuthServerOptions
        {
            IssuerUrl = "https://auth.example.com",
            JwtSigningKey = "0123456789abcdef0123456789abcdef",
            DatabaseConnectionString = "unused",
            AccessTokenLifetimeSeconds = 3600,
            RefreshTokenLifetimeSeconds = 2592000,
            AutoRefreshTokenRotation = true
        };

        return new TokenIssuer(
            options,
            _userRepositoryMock.Object,
            _clientRepositoryMock.Object,
            new Mock<IAuthorizationGrantRepository>().Object,
            refreshTokens,
            new LoginRateLimiter(options, Mock.Of<ILogger<LoginRateLimiter>>()),
            Mock.Of<ILogger<TokenIssuer>>(),
            new DeviceFlowHandler(new DeviceFlowSessionStore(), Mock.Of<ILogger<DeviceFlowHandler>>()));
    }

    private void SetupClient(string clientId, bool isConfidential, string? secret = null)
    {
        var client = new Client
        {
            ClientId = clientId,
            ClientName = clientId,
            IsConfidential = isConfidential,
            IsActive = true,
            ClientSecretHash = secret is null ? null : BuildIssuer(new RefreshTokenRepository()).HashClientSecret(secret),
            AllowedGrantTypes = [Constants.GrantTypes.RefreshToken]
        };

        _clientRepositoryMock
            .Setup(r => r.GetActiveClientAsync(clientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(client);
    }

    private void SetupUser()
    {
        _userRepositoryMock
            .Setup(r => r.GetByIdAsync(UserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new User
            {
                UserId = UserId,
                Username = "alice",
                Email = "alice@example.com",
                PasswordHash = "unused",
                IsActive = true
            });
    }

    private static TokenRequest BuildRequest(
        string clientId = ClientId,
        string? refreshToken = RefreshTokenValue) => new()
    {
        GrantType = Constants.GrantTypes.RefreshToken,
        ClientId = clientId,
        RefreshToken = refreshToken
    };
}
