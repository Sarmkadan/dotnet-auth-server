#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// ====================================================================

namespace DotnetAuthServer.Tests;

using System.IdentityModel.Tokens.Jwt;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using DotnetAuthServer.Configuration;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Domain.Entities;
using DotnetAuthServer.Domain.Models;
using DotnetAuthServer.Exceptions;
using DotnetAuthServer.Handlers;
using DotnetAuthServer.Security;
using DotnetAuthServer.Services;
using Xunit;

/// <summary>
/// Tests for the client credentials grant in <see cref="TokenIssuer"/>.
/// </summary>
public sealed class TokenIssuerClientCredentialsGrantTests
{
    private const string ClientId = "service-client";
    private const string ClientSecret = "service-secret";

    private readonly Mock<IClientRepository> _clientRepositoryMock = new();
    private readonly TokenIssuer _tokenIssuer;

    public TokenIssuerClientCredentialsGrantTests()
    {
        var options = new AuthServerOptions
        {
            IssuerUrl = "https://auth.example.com",
            JwtSigningKey = "0123456789abcdef0123456789abcdef",
            DatabaseConnectionString = "unused",
            AccessTokenLifetimeSeconds = 3600,
            RefreshTokenLifetimeSeconds = 2592000
        };

        _tokenIssuer = new TokenIssuer(
            options,
            Mock.Of<IUserRepository>(),
            _clientRepositoryMock.Object,
            Mock.Of<IAuthorizationGrantRepository>(),
            Mock.Of<IRefreshTokenRepository>(),
            new LoginRateLimiter(options, Mock.Of<ILogger<LoginRateLimiter>>()),
            Mock.Of<ILogger<TokenIssuer>>(),
            new DeviceFlowHandler(new DeviceFlowSessionStore(), Mock.Of<ILogger<DeviceFlowHandler>>()));
    }

    [Fact]
    public async Task HandleTokenRequestAsync_ClientCredentials_DisallowedScope_ThrowsInvalidScope()
    {
        // Arrange
        SetupClient(allowedGrantTypes: [Constants.GrantTypes.ClientCredentials], allowedScopes: ["read"]);
        var request = BuildRequest("read admin");

        // Act
        Func<Task> act = () => _tokenIssuer.HandleTokenRequestAsync(request);

        // Assert
        var error = (await act.Should().ThrowAsync<AuthServerException>()).Which;
        error.ErrorCode.Should().Be(Constants.ErrorCodes.InvalidScope);
    }

    [Fact]
    public async Task HandleTokenRequestAsync_ClientCredentials_OmittedScope_DefaultsToAllowedScopes()
    {
        // Arrange
        SetupClient(allowedGrantTypes: [Constants.GrantTypes.ClientCredentials], allowedScopes: ["read", "write"]);
        var request = BuildRequest(scope: null);

        // Act
        var response = await _tokenIssuer.HandleTokenRequestAsync(request);

        // Assert
        response.Scope.Should().Be("read write");

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(response.AccessToken);
        jwt.Claims.Single(c => c.Type == Constants.Claims.Scope).Value.Should().Be("read write");
    }

    [Fact]
    public async Task HandleTokenRequestAsync_ClientCredentials_GrantTypeNotAllowed_ThrowsUnauthorizedClient()
    {
        // Arrange
        SetupClient(allowedGrantTypes: [Constants.GrantTypes.AuthorizationCode], allowedScopes: ["read"]);
        var request = BuildRequest("read");

        // Act
        Func<Task> act = () => _tokenIssuer.HandleTokenRequestAsync(request);

        // Assert
        var error = (await act.Should().ThrowAsync<AuthServerException>()).Which;
        error.ErrorCode.Should().Be(Constants.ErrorCodes.UnauthorizedClient);
    }

    [Fact]
    public async Task HandleTokenRequestAsync_ClientCredentials_DuplicateScopes_AreDeDuplicated()
    {
        // Arrange
        SetupClient(allowedGrantTypes: [Constants.GrantTypes.ClientCredentials], allowedScopes: ["read", "write"]);
        var request = BuildRequest("read read write read");

        // Act
        var response = await _tokenIssuer.HandleTokenRequestAsync(request);

        // Assert
        response.Scope.Should().Be("read write");
    }

    private void SetupClient(ICollection<string> allowedGrantTypes, ICollection<string> allowedScopes)
    {
        _clientRepositoryMock
            .Setup(r => r.GetActiveClientAsync(ClientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Client
            {
                ClientId = ClientId,
                ClientSecretHash = ClientSecretVerifier.Hash(ClientSecret),
                ClientName = "Service Client",
                IsConfidential = true,
                IsActive = true,
                AllowedGrantTypes = allowedGrantTypes,
                AllowedScopes = allowedScopes
            });
    }

    private static TokenRequest BuildRequest(string? scope) => new()
    {
        ClientId = ClientId,
        ClientSecret = ClientSecret,
        GrantType = Constants.GrantTypes.ClientCredentials,
        Scope = scope
    };
}
