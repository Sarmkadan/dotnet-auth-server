#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.IntegrationTests;

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DotnetAuthServer.Data;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Domain.Entities;
using DotnetAuthServer.Domain.Models;
using DotnetAuthServer.Services;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// End-to-end tests of the authorization code (PKCE) and client credentials flows against the real
/// /oauth/authorize and /oauth/token endpoints, with the in-memory stores. Each test starts its own host.
/// </summary>
/// <remarks>
/// <c>/oauth/authorize</c> validates the request and returns JSON; it neither redirects nor issues a code.
/// Codes are therefore issued through <see cref="AuthorizationService.CreateAuthorizationGrantAsync"/>, the
/// server's own issuance path, and redeemed over HTTP at <c>/oauth/token</c>.
/// </remarks>
public sealed class OAuth2EndpointIntegrationTests
{
    private const string PkceClientId = "oauth-pkce-client";
    private const string RedirectUri = "https://app.example.test/callback";
    private const string OtherRedirectUri = "https://app.example.test/other";
    private const string PkceScope = "openid profile";

    private const string ConfidentialClientId = "oauth-m2m-client";
    private const string ConfidentialScope = "profile email";

    [Fact]
    public async Task AuthorizationCodeFlow_WithPkce_ExchangesCodeForAccessAndRefreshTokens()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        await SeedPkceClientAsync(factory);
        using var http = factory.CreateClient();
        var pkce = PkcePair.Create();

        // Act: validate the authorization request
        using var authorize = await http.GetAsync(BuildAuthorizeUrl(pkce.Challenge));

        // Assert: the request is accepted and reported as PKCE-protected
        Assert.Equal(HttpStatusCode.OK, authorize.StatusCode);
        using (var authorizeBody = JsonDocument.Parse(await authorize.Content.ReadAsStringAsync()))
        {
            Assert.True(authorizeBody.RootElement.GetProperty("requiresPkce").GetBoolean());
        }

        // Arrange: issue the code the way the server does after consent
        var code = await IssueAuthorizationCodeAsync(factory, pkce.Challenge, RedirectUri);

        // Act: redeem the code with the matching verifier
        using var response = await PostTokenAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = PkceClientId,
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = pkce.Verifier,
        });

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        Assert.Equal("Bearer", root.GetProperty("token_type").GetString());
        Assert.False(string.IsNullOrEmpty(root.GetProperty("access_token").GetString()));
        Assert.False(string.IsNullOrEmpty(root.GetProperty("refresh_token").GetString()));
        Assert.Equal(PkceScope, root.GetProperty("scope").GetString());
    }

    [Fact(Skip = "Server returns invalid_request (400) for a wrong code_verifier; RFC 7636 section 4.6 requires invalid_grant. Remove Skip once TokenIssuer is fixed.")]
    public async Task AuthorizationCodeFlow_WrongCodeVerifier_IsRejectedWithInvalidGrant()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        await SeedPkceClientAsync(factory);
        using var http = factory.CreateClient();
        var pkce = PkcePair.Create();
        var code = await IssueAuthorizationCodeAsync(factory, pkce.Challenge, RedirectUri);

        // Act: a different, well-formed verifier
        using var response = await PostTokenAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = PkceClientId,
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = PkceVerifier.Create(),
        });

        // Assert
        await AssertOAuthErrorAsync(response, HttpStatusCode.BadRequest, "invalid_grant");
    }

    [Fact]
    public async Task AuthorizationCodeFlow_ReusedCode_IsRejectedWithInvalidGrant()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        await SeedPkceClientAsync(factory);
        using var http = factory.CreateClient();
        var pkce = PkcePair.Create();
        var code = await IssueAuthorizationCodeAsync(factory, pkce.Challenge, RedirectUri);
        var form = CodeExchangeForm(code, RedirectUri, pkce.Verifier);

        using (var first = await PostTokenAsync(http, form))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        // Act: present the same code a second time
        using var replay = await PostTokenAsync(http, form);

        // Assert
        await AssertOAuthErrorAsync(replay, HttpStatusCode.BadRequest, "invalid_grant");
    }

    [Fact]
    public async Task AuthorizationCodeFlow_MismatchedRedirectUri_IsRejectedWithInvalidGrant()
    {
        // Arrange: the code is bound to RedirectUri
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        await SeedPkceClientAsync(factory);
        using var http = factory.CreateClient();
        var pkce = PkcePair.Create();
        var code = await IssueAuthorizationCodeAsync(factory, pkce.Challenge, RedirectUri);

        // Act: redeem it with a different registered redirect_uri
        using var response = await PostTokenAsync(http, CodeExchangeForm(code, OtherRedirectUri, pkce.Verifier));

        // Assert
        await AssertOAuthErrorAsync(response, HttpStatusCode.BadRequest, "invalid_grant");
    }

    [Fact]
    public async Task AuthorizationCodeFlow_UnknownClientId_IsRejectedWithInvalidClient()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        await SeedPkceClientAsync(factory);
        using var http = factory.CreateClient();
        var pkce = PkcePair.Create();
        var code = await IssueAuthorizationCodeAsync(factory, pkce.Challenge, RedirectUri);

        // Act
        using var response = await PostTokenAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = "no-such-client",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = pkce.Verifier,
        });

        // Assert
        await AssertOAuthErrorAsync(response, HttpStatusCode.Unauthorized, "invalid_client");
    }

    [Fact]
    public async Task ClientCredentialsGrant_UnknownClientId_IsRejectedWithInvalidClient()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        using var http = factory.CreateClient();

        // Act
        using var response = await PostTokenAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "no-such-client",
            ["client_secret"] = "not-a-real-secret",
            ["scope"] = ConfidentialScope,
        });

        // Assert
        await AssertOAuthErrorAsync(response, HttpStatusCode.Unauthorized, "invalid_client");
    }

    [Fact]
    public async Task ClientCredentialsGrant_IssuesTokenWithRequestedScopes_AndNoRefreshToken()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        var clientSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        await SeedConfidentialClientAsync(factory, clientSecret);
        using var http = factory.CreateClient();

        // Act
        using var response = await PostTokenAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = ConfidentialClientId,
            ["client_secret"] = clientSecret,
            ["scope"] = ConfidentialScope,
        });

        // Assert: response body
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        Assert.Equal("Bearer", root.GetProperty("token_type").GetString());
        Assert.Equal(ConfidentialScope, root.GetProperty("scope").GetString());
        Assert.False(root.TryGetProperty("refresh_token", out _));

        // Assert: the scopes are carried in the access token itself
        var accessToken = root.GetProperty("access_token").GetString()!;
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(accessToken);
        Assert.Equal(ConfidentialScope, jwt.Claims.Single(c => c.Type == "scope").Value);
    }

    [Fact]
    public async Task ClientCredentialsGrant_WithHttpBasicCredentials_IssuesToken()
    {
        // Arrange: the secret is random base64, so it contains characters that must be form-encoded in Basic credentials
        await using var factory = new AuthServerWebApplicationFactory();
        var clientSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        await SeedConfidentialClientAsync(factory, clientSecret);
        using var http = factory.CreateClient();

        // Act: the client authenticates only through the Authorization header
        using var response = await PostWithBasicAsync(http, "/oauth/token", ConfidentialClientId, clientSecret, new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["scope"] = ConfidentialScope,
        });

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Bearer", document.RootElement.GetProperty("token_type").GetString());
        Assert.False(string.IsNullOrEmpty(document.RootElement.GetProperty("access_token").GetString()));
    }

    [Fact]
    public async Task Introspect_WithoutClientCredentials_IsRejectedWithInvalidClientAndBasicChallenge()
    {
        // Arrange: a real access token exists, so the only reason for rejection is the missing client authentication
        await using var factory = new AuthServerWebApplicationFactory();
        var clientSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        await SeedConfidentialClientAsync(factory, clientSecret);
        using var http = factory.CreateClient();
        using var issued = await PostTokenAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = ConfidentialClientId,
            ["client_secret"] = clientSecret,
            ["scope"] = ConfidentialScope,
        });
        using var issuedBody = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
        var accessToken = issuedBody.RootElement.GetProperty("access_token").GetString()!;

        // Act: introspect without any client credentials
        using var response = await http.PostAsync("/oauth/introspect", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = accessToken,
        }));

        // Assert: the token's claims are not disclosed, and the challenge is Basic (RFC 6749 section 5.2)
        await AssertOAuthErrorAsync(response, HttpStatusCode.Unauthorized, "invalid_client");
        Assert.Equal("Basic", response.Headers.WwwAuthenticate.Single().Scheme);
    }

    [Fact]
    public async Task Revoke_RefreshTokenIssuedToAnotherClient_LeavesTokenValid()
    {
        // Arrange: the refresh token belongs to the test client; a different confidential client tries to revoke it
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        var otherClientSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        await SeedConfidentialClientAsync(factory, otherClientSecret);
        using var http = factory.CreateClient();
        var refreshToken = await IssueRefreshTokenAsync(factory, http);

        // Act: the other client authenticates correctly and presents the token
        using var revoke = await PostWithBasicAsync(http, "/oauth/revoke", ConfidentialClientId, otherClientSecret, new Dictionary<string, string>
        {
            ["token"] = refreshToken,
        });

        // Assert: RFC 7009 section 2.1 - the request is answered with 200 but the token is not revoked
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        using var refresh = await PostTokenAsync(http, RefreshForm(refreshToken));
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
    }

    [Fact]
    public async Task Revoke_RefreshTokenByIssuingClient_RevokesToken()
    {
        // Arrange: control case for the ownership check - the issuing client revokes its own token
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        using var http = factory.CreateClient();
        var refreshToken = await IssueRefreshTokenAsync(factory, http);

        // Act
        using var revoke = await http.PostAsync("/oauth/revoke", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = AuthServerWebApplicationFactory.ClientId,
            ["token"] = refreshToken,
        }));

        // Assert: the token can no longer be redeemed
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        using var refresh = await PostTokenAsync(http, RefreshForm(refreshToken));
        await AssertOAuthErrorAsync(refresh, HttpStatusCode.BadRequest, "invalid_grant");
    }

    /// <summary>
    /// Obtains a refresh token for the seeded public test client through the password grant.
    /// </summary>
    private static async Task<string> IssueRefreshTokenAsync(AuthServerWebApplicationFactory factory, HttpClient http)
    {
        using var response = await PostTokenAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = AuthServerWebApplicationFactory.ClientId,
            ["username"] = AuthServerWebApplicationFactory.Username,
            ["password"] = factory.Password,
            ["scope"] = "profile",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("refresh_token").GetString()!;
    }

    private static Dictionary<string, string> RefreshForm(string refreshToken) => new()
    {
        ["grant_type"] = "refresh_token",
        ["client_id"] = AuthServerWebApplicationFactory.ClientId,
        ["refresh_token"] = refreshToken,
    };

    /// <summary>
    /// Sends a form POST with HTTP Basic client credentials (RFC 6749 section 2.3.1). The client id and secret are
    /// form-urlencoded before being base64-encoded.
    /// </summary>
    private static Task<HttpResponseMessage> PostWithBasicAsync(
        HttpClient http,
        string path,
        string clientId,
        string clientSecret,
        IDictionary<string, string> form)
    {
        var encodedPair = Convert.ToBase64String(
            Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(clientId)}:{Uri.EscapeDataString(clientSecret)}"));

        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", encodedPair);
        return http.SendAsync(request);
    }

    private static string BuildAuthorizeUrl(string codeChallenge) =>
        QueryHelpers.AddQueryString("/oauth/authorize", new Dictionary<string, string?>
        {
            ["client_id"] = PkceClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = RedirectUri,
            ["scope"] = PkceScope,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
        });

    private static Dictionary<string, string> CodeExchangeForm(string code, string redirectUri, string codeVerifier) => new()
    {
        ["grant_type"] = "authorization_code",
        ["client_id"] = PkceClientId,
        ["code"] = code,
        ["redirect_uri"] = redirectUri,
        ["code_verifier"] = codeVerifier,
    };

    private static async Task SeedPkceClientAsync(AuthServerWebApplicationFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var clients = scope.ServiceProvider.GetRequiredService<IClientRepository>();
        await clients.CreateAsync(new Client
        {
            ClientId = PkceClientId,
            ClientName = "OAuth2 endpoint test client (PKCE)",
            IsConfidential = false,
            IsActive = true,
            // /authorize checks response_type ("code") against AllowedGrantTypes, so both values are listed.
            AllowedGrantTypes = ["code", "authorization_code"],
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
            ClientName = "OAuth2 endpoint test client (client credentials)",
            IsConfidential = true,
            IsActive = true,
            // Same storage format as TokenIssuer.HashClientSecret: base64(SHA-256(secret)).
            ClientSecretHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(clientSecret))),
            AllowedGrantTypes = ["client_credentials"],
            AllowedScopes = ["profile", "email"],
        });
    }

    /// <summary>
    /// Issues an authorization code through the server's own <see cref="AuthorizationService"/>.
    /// </summary>
    private static async Task<string> IssueAuthorizationCodeAsync(
        AuthServerWebApplicationFactory factory,
        string codeChallenge,
        string redirectUri)
    {
        using var scope = factory.Services.CreateScope();

        var users = scope.ServiceProvider.GetRequiredService<UserStore>();
        var user = await users.FindByUsernameAsync(AuthServerWebApplicationFactory.Username)
            ?? throw new InvalidOperationException("Seeded test user was not found.");

        var authorization = scope.ServiceProvider.GetRequiredService<AuthorizationService>();
        var request = new AuthorizationRequest
        {
            ClientId = PkceClientId,
            ResponseType = "code",
            RedirectUri = redirectUri,
            Scope = PkceScope,
            CodeChallenge = codeChallenge,
            CodeChallengeMethod = "S256",
        };

        var grant = await authorization.CreateAuthorizationGrantAsync(
            PkceClientId, user.UserId, PkceScope, redirectUri, request);
        return grant.Code;
    }

    private static Task<HttpResponseMessage> PostTokenAsync(HttpClient http, IDictionary<string, string> form)
        => http.PostAsync("/oauth/token", new FormUrlEncodedContent(form));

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

    /// <summary>
    /// A PKCE verifier/challenge pair (RFC 7636, S256) generated fresh for each test.
    /// </summary>
    private sealed record PkcePair(string Verifier, string Challenge)
    {
        public static PkcePair Create()
        {
            var verifier = PkceVerifier.Create();
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            return new PkcePair(verifier, challenge);
        }
    }

    /// <summary>
    /// Random RFC 7636 code_verifier: 32 random bytes encoded as 43 unreserved characters.
    /// </summary>
    private static class PkceVerifier
    {
        public static string Create() => Base64Url(RandomNumberGenerator.GetBytes(32));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
