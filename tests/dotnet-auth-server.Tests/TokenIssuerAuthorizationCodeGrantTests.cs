#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// ====================================================================

namespace DotnetAuthServer.Tests;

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
/// Tests for the authorization code grant in <see cref="TokenIssuer"/>.
/// </summary>
public sealed class TokenIssuerAuthorizationCodeGrantTests
{
    private const string ClientId = "code-client";
    private const string OtherClientId = "other-client";
    private const string UserId = "user-1";
    private const string Code = "authorization-code-value";
    private const string RedirectUri = "https://app.example.com/callback";

    private readonly Mock<IUserRepository> _userRepositoryMock = new();
    private readonly Mock<IClientRepository> _clientRepositoryMock = new();

    [Fact]
    public async Task AuthorizationCode_CodeIssuedToAnotherClient_ThrowsInvalidGrantAndKeepsCodeUnused()
    {
        // Arrange
        SetupClient(ClientId, isConfidential: false);
        SetupClient(OtherClientId, isConfidential: false);
        SetupUser();
        var grants = new AuthorizationGrantRepository();
        await grants.CreateAsync(NewGrant());
        var issuer = BuildIssuer(grants);

        // Act: a different client presents the code
        Func<Task> act = () => issuer.HandleTokenRequestAsync(BuildRequest(clientId: OtherClientId));

        // Assert
        var error = (await act.Should().ThrowAsync<AuthServerException>()).Which;
        error.ErrorCode.Should().Be(Constants.ErrorCodes.InvalidGrant);
        (await grants.GetByCodeAsync(Code))!.IsUsed.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("wrong-secret")]
    public async Task AuthorizationCode_ConfidentialClientWithMissingOrWrongSecret_ThrowsInvalidClient(string? clientSecret)
    {
        // Arrange
        SetupClient(ClientId, isConfidential: true, secret: "correct-secret");
        SetupUser();
        var grants = new AuthorizationGrantRepository();
        await grants.CreateAsync(NewGrant());
        var issuer = BuildIssuer(grants);

        // Act
        Func<Task> act = () => issuer.HandleTokenRequestAsync(BuildRequest(clientSecret: clientSecret));

        // Assert
        await act.Should().ThrowAsync<InvalidClientException>();
        (await grants.GetByCodeAsync(Code))!.IsUsed.Should().BeFalse();
    }

    [Fact]
    public async Task AuthorizationCode_ConfidentialClientWithCorrectSecret_IssuesTokens()
    {
        // Arrange
        SetupClient(ClientId, isConfidential: true, secret: "correct-secret");
        SetupUser();
        var grants = new AuthorizationGrantRepository();
        await grants.CreateAsync(NewGrant());
        var issuer = BuildIssuer(grants);

        // Act
        var response = await issuer.HandleTokenRequestAsync(BuildRequest(clientSecret: "correct-secret"));

        // Assert
        response.AccessToken.Should().NotBeNullOrWhiteSpace();
        response.RefreshToken.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task AuthorizationCode_ClientNotFoundOrInactive_ThrowsInvalidClient()
    {
        // Arrange: the grant is valid, but the client lookup returns nothing
        SetupUser();
        var grants = new AuthorizationGrantRepository();
        await grants.CreateAsync(NewGrant());
        var issuer = BuildIssuer(grants);

        // Act
        Func<Task> act = () => issuer.HandleTokenRequestAsync(BuildRequest());

        // Assert
        await act.Should().ThrowAsync<InvalidClientException>();
    }

    [Fact]
    public async Task AuthorizationCode_RedirectUriDiffersOnlyInCase_ThrowsInvalidGrant()
    {
        // Arrange
        SetupClient(ClientId, isConfidential: false);
        SetupUser();
        var grants = new AuthorizationGrantRepository();
        await grants.CreateAsync(NewGrant());
        var issuer = BuildIssuer(grants);

        // Act: RFC 6749 4.1.3 requires an exact match
        Func<Task> act = () => issuer.HandleTokenRequestAsync(
            BuildRequest(redirectUri: "https://APP.example.com/callback"));

        // Assert
        var error = (await act.Should().ThrowAsync<AuthServerException>()).Which;
        error.ErrorCode.Should().Be(Constants.ErrorCodes.InvalidGrant);
        (await grants.GetByCodeAsync(Code))!.IsUsed.Should().BeFalse();
    }

    [Fact]
    public async Task AuthorizationCode_ParallelRedemptions_ExactlyOneSucceeds()
    {
        // Arrange
        SetupClient(ClientId, isConfidential: false);
        SetupUser();
        var grants = new AuthorizationGrantRepository();
        await grants.CreateAsync(NewGrant());
        var issuer = BuildIssuer(grants);
        const int attempts = 16;
        using var startGate = new ManualResetEventSlim(false);

        // Act: release all redemptions at once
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

    private TokenIssuer BuildIssuer(IAuthorizationGrantRepository grants)
    {
        var options = new AuthServerOptions
        {
            IssuerUrl = "https://auth.example.com",
            JwtSigningKey = "0123456789abcdef0123456789abcdef",
            DatabaseConnectionString = "unused",
            AccessTokenLifetimeSeconds = 3600,
            RefreshTokenLifetimeSeconds = 2592000
        };

        return new TokenIssuer(
            options,
            _userRepositoryMock.Object,
            _clientRepositoryMock.Object,
            grants,
            new Mock<IRefreshTokenRepository>().Object,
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
            ClientSecretHash = secret is null ? null : BuildIssuer(new AuthorizationGrantRepository()).HashClientSecret(secret),
            AllowedGrantTypes = [Constants.GrantTypes.AuthorizationCode]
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

    private static AuthorizationGrant NewGrant() => new()
    {
        GrantId = Guid.NewGuid().ToString(),
        Code = Code,
        ClientId = ClientId,
        UserId = UserId,
        RequestedScopes = "openid",
        GrantedScopes = "openid",
        RedirectUri = RedirectUri,
        ExpiresAt = DateTime.UtcNow.AddMinutes(5)
    };

    private static TokenRequest BuildRequest(
        string clientId = ClientId,
        string? clientSecret = null,
        string redirectUri = RedirectUri) => new()
    {
        GrantType = Constants.GrantTypes.AuthorizationCode,
        ClientId = clientId,
        ClientSecret = clientSecret,
        Code = Code,
        RedirectUri = redirectUri
    };
}
