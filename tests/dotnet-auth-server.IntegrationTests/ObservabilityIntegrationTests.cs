#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.IntegrationTests;

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Checks that the discovery document, the JWKS and the tokens issued by <c>/oauth/token</c> describe the same
/// signing key, and that error bodies carry a correlation id. Each test starts its own host with in-memory stores.
/// </summary>
public sealed class ObservabilityIntegrationTests
{
    private const string ConfidentialClientId = "observability-m2m-client";
    private const string RequestIdHeader = "X-Request-Id";
    private const string TestRequestId = "observability-test-request";

    [Fact]
    public async Task DiscoveryAndJwks_DescribeTheKidOfEveryIssuedAccessToken()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        var clientSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        await SeedConfidentialClientAsync(factory, clientSecret);
        using var http = factory.CreateClient();

        // Act: one access token per grant that signs with the shared key (user path and client path)
        var passwordToken = await RequestAccessTokenAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = AuthServerWebApplicationFactory.ClientId,
            ["username"] = AuthServerWebApplicationFactory.Username,
            ["password"] = factory.Password,
            ["scope"] = "profile",
        });
        var clientCredentialsToken = await RequestAccessTokenAsync(http, new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = ConfidentialClientId,
            ["client_secret"] = clientSecret,
            ["scope"] = "profile",
        });

        // Act: read the metadata the way a resource server would, by following jwks_uri
        var discovery = await GetJsonAsync(http, "/.well-known/openid-configuration");
        var jwksPath = new Uri(discovery.GetProperty("jwks_uri").GetString()!).AbsolutePath;
        var jwks = await GetJsonAsync(http, jwksPath);

        // Assert: exactly one published key, public part only
        var keys = jwks.GetProperty("keys").EnumerateArray().ToList();
        Assert.Single(keys);
        var key = keys[0];
        Assert.Equal("oct", key.GetProperty("kty").GetString());
        Assert.Equal("sig", key.GetProperty("use").GetString());
        Assert.False(
            key.TryGetProperty("k", out var secret) && secret.ValueKind != JsonValueKind.Null,
            "The shared secret must never be published in the JWKS.");

        // Assert: every issued token names that key and the advertised issuer and algorithm
        var advertisedAlgs = discovery.GetProperty("id_token_signing_alg_values_supported")
            .EnumerateArray().Select(alg => alg.GetString()).ToList();
        foreach (var token in new[] { passwordToken, clientCredentialsToken })
        {
            var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);

            Assert.Equal(key.GetProperty("kid").GetString(), jwt.Header.Kid);
            Assert.Equal(key.GetProperty("alg").GetString(), jwt.Header.Alg);
            Assert.Contains(jwt.Header.Alg, advertisedAlgs);
            Assert.Equal(discovery.GetProperty("issuer").GetString(), jwt.Issuer);
        }
    }

    [Fact]
    public async Task OAuthError_BodyCarriesTraceId_MatchingRequestIdHeader()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        using var http = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:example:unsupported-grant",
            }),
        };
        request.Headers.Add(RequestIdHeader, TestRequestId);

        // Act
        using var response = await http.SendAsync(request);

        // Assert: the client-supplied request id is echoed, and the error body names a correlation id.
        // Without an attached trace listener the id falls back to the request id; with one it is the W3C trace id.
        Assert.False(response.IsSuccessStatusCode);
        Assert.Equal(TestRequestId, response.Headers.GetValues(RequestIdHeader).Single());

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(document.RootElement.TryGetProperty("error", out _));
        var traceId = document.RootElement.GetProperty("trace_id").GetString();
        Assert.NotNull(traceId);
        Assert.True(
            traceId == TestRequestId || Regex.IsMatch(traceId, "^[0-9a-f]{32}$"),
            $"trace_id '{traceId}' is neither the request id nor a W3C trace id.");
    }

    private static async Task<string> RequestAccessTokenAsync(HttpClient http, IDictionary<string, string> form)
    {
        using var response = await http.PostAsync("/oauth/token", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("Token response did not contain an access_token.");
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient http, string path)
    {
        using var response = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static async Task SeedConfidentialClientAsync(AuthServerWebApplicationFactory factory, string clientSecret)
    {
        using var scope = factory.Services.CreateScope();
        var clients = scope.ServiceProvider.GetRequiredService<IClientRepository>();
        await clients.CreateAsync(new Client
        {
            ClientId = ConfidentialClientId,
            ClientName = "Observability test client (client credentials)",
            IsConfidential = true,
            IsActive = true,
            // Same storage format as TokenIssuer.HashClientSecret: base64(SHA-256(secret)).
            ClientSecretHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(clientSecret))),
            AllowedGrantTypes = ["client_credentials"],
            AllowedScopes = ["profile"],
        });
    }
}
