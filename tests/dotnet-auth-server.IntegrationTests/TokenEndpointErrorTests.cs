#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.IntegrationTests;

using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Pins the OAuth error contract of <c>POST /oauth/token</c> (RFC 6749 section 5.2) and the routing of the
/// introspection and revocation aliases, against the real host with the in-memory stores.
/// </summary>
public sealed class TokenEndpointErrorTests
{
    private const string PublicClientId = "token-error-public-client";
    private const string ConfidentialClientId = "token-error-confidential-client";
    private const string RedirectUri = "https://app.example.test/callback";
    private const string ConfidentialScope = "profile email";

    [Fact]
    public async Task TokenEndpoint_MissingGrantType_ReturnsInvalidRequest()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await SeedPublicClientAsync(factory);
        using var http = factory.CreateClient();

        // Act
        using var response = await PostFormAsync(http, "/oauth/token", new Dictionary<string, string>
        {
            ["client_id"] = PublicClientId,
        });

        // Assert
        await AssertOAuthErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request");
    }

    [Fact]
    public async Task TokenEndpoint_UnknownGrantType_ReturnsUnsupportedGrantType()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await SeedPublicClientAsync(factory);
        using var http = factory.CreateClient();

        // Act
        using var response = await PostFormAsync(http, "/oauth/token", new Dictionary<string, string>
        {
            ["grant_type"] = "urn:example:no-such-grant",
            ["client_id"] = PublicClientId,
        });

        // Assert
        await AssertOAuthErrorAsync(response, HttpStatusCode.BadRequest, "unsupported_grant_type");
    }

    [Fact]
    public async Task TokenEndpoint_JsonBodyInsteadOfForm_ReturnsUnsupportedMediaType()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        using var http = factory.CreateClient();
        using var content = new StringContent(
            JsonSerializer.Serialize(new { grant_type = "client_credentials", client_id = ConfidentialClientId }),
            Encoding.UTF8,
            "application/json");

        // Act
        using var response = await http.PostAsync("/oauth/token", content);

        // Assert: the form-only action rejects the media type before any grant logic runs; never a 500
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task ClientCredentialsGrant_UnknownClientId_ReturnsInvalidClientErrorBody()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        using var http = factory.CreateClient();

        // Act
        using var response = await PostFormAsync(http, "/oauth/token", new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "no-such-client",
            ["client_secret"] = "not-a-real-secret",
            ["scope"] = ConfidentialScope,
        });

        // Assert: 401 with a WWW-Authenticate challenge (RFC 6749 section 5.2) and the error/error_description body.
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(response.Headers.Contains("WWW-Authenticate"));
        await AssertOAuthErrorAsync(response, HttpStatusCode.Unauthorized, "invalid_client");
    }

    [Fact]
    public async Task AuthorizationCodeGrant_UnknownCode_ReturnsInvalidGrant()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await SeedPublicClientAsync(factory);
        using var http = factory.CreateClient();

        // Act: a code the server never issued
        using var response = await PostFormAsync(http, "/oauth/token", new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = PublicClientId,
            ["code"] = Base64Url(RandomNumberGenerator.GetBytes(32)),
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = Base64Url(RandomNumberGenerator.GetBytes(32)),
        });

        // Assert
        await AssertOAuthErrorAsync(response, HttpStatusCode.BadRequest, "invalid_grant");
    }

    [Fact(Skip = "RFC 6749 section 5.1 requires Cache-Control: no-store on token responses, but neither TokenController nor ErrorHandlingMiddleware sets it. Remove Skip once the token response carries the header.")]
    public async Task ClientCredentialsGrant_SuccessResponse_CarriesCacheControlNoStore()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        var clientSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        await SeedConfidentialClientAsync(factory, clientSecret);
        using var http = factory.CreateClient();

        // Act
        using var response = await PostFormAsync(http, "/oauth/token", new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = ConfidentialClientId,
            ["client_secret"] = clientSecret,
            ["scope"] = ConfidentialScope,
        });

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Theory]
    [InlineData("/oauth/token/introspect")]
    [InlineData("/oauth/introspect")]
    public async Task Introspect_GarbageToken_ReturnsInactiveWith200(string path)
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await SeedPublicClientAsync(factory);
        using var http = factory.CreateClient();

        // Act
        using var response = await PostFormAsync(http, path, new Dictionary<string, string>
        {
            ["client_id"] = PublicClientId,
            ["token"] = "this-is-not-a-token",
        });

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(document.RootElement.GetProperty("active").GetBoolean());
    }

    [Theory]
    [InlineData("/oauth/token/revoke")]
    [InlineData("/oauth/revoke")]
    public async Task Revoke_UnknownToken_RoutesToRevocationAndReturns200(string path)
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await SeedPublicClientAsync(factory);
        using var http = factory.CreateClient();

        // Act
        using var response = await PostFormAsync(http, path, new Dictionary<string, string>
        {
            ["client_id"] = PublicClientId,
            ["token"] = "this-is-not-a-token",
        });

        // Assert: RFC 7009 section 2.2 - an unknown token is not an error
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static Task<HttpResponseMessage> PostFormAsync(HttpClient http, string path, IDictionary<string, string> form)
        => http.PostAsync(path, new FormUrlEncodedContent(form));

    /// <summary>
    /// Asserts an RFC 6749 section 5.2 error response: status, JSON content type, and the error and error_description members.
    /// </summary>
    private static async Task AssertOAuthErrorAsync(HttpResponseMessage response, HttpStatusCode expectedStatus, string expectedError)
    {
        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        Assert.Equal(expectedError, root.GetProperty("error").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("error_description").GetString()));
    }

    private static async Task SeedPublicClientAsync(AuthServerWebApplicationFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var clients = scope.ServiceProvider.GetRequiredService<IClientRepository>();
        await clients.CreateAsync(new Client
        {
            ClientId = PublicClientId,
            ClientName = "Token endpoint error test client (public)",
            IsConfidential = false,
            IsActive = true,
            AllowedGrantTypes = ["authorization_code"],
            AllowedScopes = ["openid", "profile"],
            RedirectUris = [RedirectUri],
        });
    }

    private static async Task SeedConfidentialClientAsync(AuthServerWebApplicationFactory factory, string clientSecret)
    {
        using var scope = factory.Services.CreateScope();
        var clients = scope.ServiceProvider.GetRequiredService<IClientRepository>();
        await clients.CreateAsync(new Client
        {
            ClientId = ConfidentialClientId,
            ClientName = "Token endpoint error test client (client credentials)",
            IsConfidential = true,
            IsActive = true,
            // Same storage format as TokenIssuer.HashClientSecret: base64(SHA-256(secret)).
            ClientSecretHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(clientSecret))),
            AllowedGrantTypes = ["client_credentials"],
            AllowedScopes = ["profile", "email"],
        });
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
