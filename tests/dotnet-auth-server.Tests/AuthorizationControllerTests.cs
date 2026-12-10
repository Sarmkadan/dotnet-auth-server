using System.Threading;
using System.Threading.Tasks;
using DotnetAuthServer.Configuration;
using DotnetAuthServer.Controllers;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Domain.Entities;
using DotnetAuthServer.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace DotnetAuthServer.Tests;

public sealed class AuthorizationControllerTests
{
    private const string ClientId = "client-1";
    private const string RegisteredRedirectUri = "https://app.example/callback";

    private readonly Mock<IClientRepository> _clientRepoMock = new();
    private readonly Mock<IAuthorizationGrantRepository> _grantRepoMock = new();
    private readonly Mock<DotnetAuthServer.Services.IConsentRepository> _consentRepoMock = new();
    private readonly Mock<IUserRepository> _userRepoMock = new();
    private readonly Mock<ILogger<AuthorizationController>> _controllerLoggerMock = new();
    private readonly AuthServerOptions _options = new()
    {
        SupportedScopes = new[] { "openid", "profile", "email" },
        AuthorizationCodeLifetimeSeconds = 300,
        RequirePkceForAllClients = false
    };

    public AuthorizationControllerTests()
    {
        _clientRepoMock
            .Setup(r => r.GetActiveClientAsync(ClientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Client
            {
                ClientId = ClientId,
                ClientName = "Test Client",
                IsConfidential = true,
                RedirectUris = [RegisteredRedirectUri],
                AllowedGrantTypes = ["authorization_code"]
            });
    }

    private AuthorizationController CreateController()
    {
        var authorizationService = new AuthorizationService(
            _options,
            _clientRepoMock.Object,
            _grantRepoMock.Object,
            Mock.Of<ILogger<AuthorizationService>>());

        var consentService = new ConsentService(_consentRepoMock.Object, _options);

        return new AuthorizationController(
            authorizationService,
            consentService,
            _userRepoMock.Object,
            _clientRepoMock.Object,
            _controllerLoggerMock.Object);
    }

    private Task<IActionResult> AuthorizeAsync(string? clientId, string? redirectUri, string? scope = null, string? state = null)
        => CreateController().AuthorizeAsync(
            client_id: clientId,
            response_type: "code",
            redirect_uri: redirectUri,
            scope: scope,
            state: state,
            nonce: null,
            code_challenge: null,
            code_challenge_method: null,
            display: null,
            prompt: null,
            max_age: null,
            login_hint: null,
            cancellationToken: CancellationToken.None);

    [Fact]
    public async Task AuthorizeAsync_UnregisteredRedirectUri_ReturnsBadRequestJsonWithoutRedirect()
    {
        // Arrange
        const string evilRedirectUri = "https://evil.example/steal";

        // Act
        var result = await AuthorizeAsync(ClientId, evilRedirectUri, scope: "openid");

        // Assert
        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(400, objectResult.StatusCode);
        var body = Assert.IsAssignableFrom<IDictionary<string, object>>(objectResult.Value);
        Assert.Equal(Constants.ErrorCodes.InvalidRequest, body["error"]);
    }

    [Fact]
    public async Task AuthorizeAsync_UnknownClient_ReturnsJsonErrorWithoutRedirect()
    {
        // Arrange
        const string unknownClientId = "unknown-client";

        // Act
        var result = await AuthorizeAsync(unknownClientId, RegisteredRedirectUri, scope: "openid");

        // Assert
        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(401, objectResult.StatusCode);
        var body = Assert.IsAssignableFrom<IDictionary<string, object>>(objectResult.Value);
        Assert.Equal(Constants.ErrorCodes.InvalidClient, body["error"]);
    }

    [Fact]
    public async Task AuthorizeAsync_RegisteredRedirectUriWithInvalidScope_RedirectsWithError()
    {
        // Arrange
        const string scope = "bogus";

        // Act
        var result = await AuthorizeAsync(ClientId, RegisteredRedirectUri, scope: scope);

        // Assert
        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.StartsWith(RegisteredRedirectUri + "?", redirect.Url);
        Assert.Contains($"error={Constants.ErrorCodes.InvalidScope}", redirect.Url);
    }

    [Fact]
    public async Task AuthorizeAsync_StateContainingQueryDelimiters_IsEscapedInRedirect()
    {
        // Arrange
        const string state = "abc&x=1";

        // Act
        var result = await AuthorizeAsync(ClientId, RegisteredRedirectUri, scope: "bogus", state: state);

        // Assert
        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Contains("state=abc%26x%3D1", redirect.Url);
        Assert.DoesNotContain("&x=1", redirect.Url);
    }
}
