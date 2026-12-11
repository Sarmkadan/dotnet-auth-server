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
/// Tests for the resource owner password credentials grant in <see cref="TokenIssuer"/>.
/// </summary>
public sealed class TokenIssuerPasswordGrantTests
{
    private const string ClientId = "password-client";
    private const string Username = "alice";
    private const string CorrectPassword = "correct-password";
    private const string IpAddress = "203.0.113.10";

    private readonly Mock<IUserRepository> _userRepositoryMock = new();
    private readonly Mock<IClientRepository> _clientRepositoryMock = new();
    private readonly TokenIssuer _tokenIssuer;

    public TokenIssuerPasswordGrantTests()
    {
        var options = new AuthServerOptions
        {
            IssuerUrl = "https://auth.example.com",
            JwtSigningKey = "0123456789abcdef0123456789abcdef",
            DatabaseConnectionString = "unused",
            AccessTokenLifetimeSeconds = 3600,
            RefreshTokenLifetimeSeconds = 2592000,
            // One failure is enough to block the username, so a test can observe that a failure was recorded
            FailedLoginAttemptThreshold = 1
        };

        var loginRateLimiter = new LoginRateLimiter(options, Mock.Of<ILogger<LoginRateLimiter>>());

        _tokenIssuer = new TokenIssuer(
            options,
            _userRepositoryMock.Object,
            _clientRepositoryMock.Object,
            new Mock<IAuthorizationGrantRepository>().Object,
            new Mock<IRefreshTokenRepository>().Object,
            loginRateLimiter,
            Mock.Of<ILogger<TokenIssuer>>(),
            new DeviceFlowHandler(new DeviceFlowSessionStore(), Mock.Of<ILogger<DeviceFlowHandler>>()));
    }

    [Fact]
    public async Task HandleTokenRequestAsync_WrongPassword_ThrowsInvalidGrantAndCountsFailure()
    {
        // Arrange
        SetupClient(allowedGrantTypes: ["password"]);
        SetupUser(CorrectPassword);
        var wrongPasswordRequest = BuildRequest("not-the-password");

        // Act
        Func<Task> act = () => _tokenIssuer.HandleTokenRequestAsync(wrongPasswordRequest);

        // Assert
        var error = (await act.Should().ThrowAsync<AuthServerException>()).Which;
        error.ErrorCode.Should().Be(Constants.ErrorCodes.InvalidGrant);
        error.ErrorDescription.Should().Be("Invalid credentials");

        // The failure was recorded: the username is now blocked even with the right password
        Func<Task> retry = () => _tokenIssuer.HandleTokenRequestAsync(BuildRequest(CorrectPassword));
        var blocked = (await retry.Should().ThrowAsync<AuthServerException>()).Which;
        blocked.StatusCode.Should().Be(429);
    }

    [Fact]
    public async Task HandleTokenRequestAsync_CorrectPassword_IssuesAccessAndRefreshTokens()
    {
        // Arrange
        SetupClient(allowedGrantTypes: ["password", "refresh_token"]);
        SetupUser(CorrectPassword);
        var request = BuildRequest(CorrectPassword);

        // Act
        var response = await _tokenIssuer.HandleTokenRequestAsync(request);

        // Assert
        response.AccessToken.Should().NotBeNullOrWhiteSpace();
        response.RefreshToken.Should().NotBeNullOrWhiteSpace();
        response.TokenType.Should().Be(Constants.TokenTypes.Bearer);
    }

    [Fact]
    public async Task HandleTokenRequestAsync_UnknownUser_ThrowsInvalidGrant()
    {
        // Arrange
        SetupClient(allowedGrantTypes: ["password"]);
        _userRepositoryMock
            .Setup(r => r.GetByUsernameAsync(Username, It.IsAny<CancellationToken>()))
            .ReturnsAsync((User?)null);
        var request = BuildRequest(CorrectPassword);

        // Act
        Func<Task> act = () => _tokenIssuer.HandleTokenRequestAsync(request);

        // Assert
        var error = (await act.Should().ThrowAsync<AuthServerException>()).Which;
        error.ErrorCode.Should().Be(Constants.ErrorCodes.InvalidGrant);
        error.ErrorDescription.Should().Be("Invalid credentials");
    }

    [Fact]
    public async Task HandleTokenRequestAsync_ClientWithoutPasswordGrant_ThrowsUnauthorizedClient()
    {
        // Arrange
        SetupClient(allowedGrantTypes: ["refresh_token"]);
        SetupUser(CorrectPassword);
        var request = BuildRequest(CorrectPassword);

        // Act
        Func<Task> act = () => _tokenIssuer.HandleTokenRequestAsync(request);

        // Assert
        var error = (await act.Should().ThrowAsync<UnauthorizedClientException>()).Which;
        error.ErrorCode.Should().Be(Constants.ErrorCodes.UnauthorizedClient);
    }

    [Fact]
    public async Task HandleTokenRequestAsync_UnknownClient_ThrowsInvalidClient()
    {
        // Arrange
        _clientRepositoryMock
            .Setup(r => r.GetActiveClientAsync(ClientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Client?)null);
        SetupUser(CorrectPassword);
        var request = BuildRequest(CorrectPassword);

        // Act
        Func<Task> act = () => _tokenIssuer.HandleTokenRequestAsync(request);

        // Assert
        var error = (await act.Should().ThrowAsync<InvalidClientException>()).Which;
        error.ErrorCode.Should().Be(Constants.ErrorCodes.InvalidClient);
    }

    private void SetupClient(ICollection<string> allowedGrantTypes)
    {
        var client = new Client
        {
            ClientId = ClientId,
            ClientName = "Password Client",
            IsConfidential = false,
            IsActive = true,
            AllowedGrantTypes = allowedGrantTypes
        };

        _clientRepositoryMock
            .Setup(r => r.GetActiveClientAsync(ClientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(client);
    }

    private void SetupUser(string password)
    {
        var user = new User
        {
            UserId = "user-1",
            Username = Username,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(password, workFactor: 4),
            IsActive = true
        };

        _userRepositoryMock
            .Setup(r => r.GetByUsernameAsync(Username, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
    }

    private static TokenRequest BuildRequest(string password) => new()
    {
        ClientId = ClientId,
        GrantType = Constants.GrantTypes.Password,
        Username = Username,
        Password = password,
        Scope = "openid",
        IpAddress = IpAddress
    };
}
