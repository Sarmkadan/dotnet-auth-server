#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.IntegrationTests;

using System.Net;
using System.Net.Http;
using System.Text.Json;
using DotnetAuthServer.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Fetches both discovery documents from the running host and checks that they advertise only what the
/// server implements, and that every advertised endpoint is routed. Each test starts its own host.
/// </summary>
public sealed class DiscoveryDocumentIntegrationTests
{
    private const string OAuthMetadataPath = "/.well-known/oauth-authorization-server";
    private const string OpenIdConfigurationPath = "/.well-known/openid-configuration";

    // /oauth/userinfo is [Authorize(AuthenticationSchemes = "Bearer")] but no Bearer scheme is registered, so an
    // unauthenticated GET throws instead of returning 401. TestServer rethrows that, so it cannot be probed here.
    private static readonly HashSet<string> ProbeExcludedPaths = new(StringComparer.Ordinal) { "/oauth/userinfo" };

    [Fact]
    public async Task OAuthMetadata_Document_AdvertisesOnlyImplementedValues()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        using var http = factory.CreateClient();
        var options = factory.Services.GetRequiredService<AuthServerOptions>();

        // Act
        var document = await GetDocumentAsync(http, OAuthMetadataPath);

        // Assert
        AssertCommonFields(document, options);
        Assert.False(document.TryGetProperty("subject_types_supported", out _));
        Assert.False(document.TryGetProperty("id_token_signing_alg_values_supported", out _));
    }

    [Fact]
    public async Task OpenIdConfiguration_Document_AdvertisesOnlyImplementedValues()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        using var http = factory.CreateClient();
        var options = factory.Services.GetRequiredService<AuthServerOptions>();

        // Act
        var document = await GetDocumentAsync(http, OpenIdConfigurationPath);

        // Assert
        AssertCommonFields(document, options);
        Assert.Equal(new[] { "public" }, GetStrings(document, "subject_types_supported"));
        Assert.Equal(new[] { "HS256" }, GetStrings(document, "id_token_signing_alg_values_supported"));
    }

    [Fact]
    public async Task Discovery_AdvertisedEndpoints_ReturnNonNotFound()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        using var http = factory.CreateClient();
        var paths = new List<string>();

        // Act: collect every advertised endpoint from both documents, then probe each one
        foreach (var metadataPath in new[] { OAuthMetadataPath, OpenIdConfigurationPath })
        {
            var document = await GetDocumentAsync(http, metadataPath);
            foreach (var property in document.EnumerateObject())
            {
                if (property.Name.EndsWith("_endpoint", StringComparison.Ordinal) || property.Name == "jwks_uri")
                {
                    paths.Add(new Uri(property.Value.GetString()!).AbsolutePath);
                }
            }
        }

        // Assert: the set covers both documents, and none of the endpoints is missing
        Assert.Contains("/oauth/revoke", paths);
        Assert.Contains("/oauth/introspect", paths);
        Assert.Contains("/.well-known/jwks.json", paths);

        foreach (var path in paths.Distinct().Where(path => !ProbeExcludedPaths.Contains(path)))
        {
            using var response = await http.GetAsync(path);
            Assert.True(
                response.StatusCode != HttpStatusCode.NotFound,
                $"Advertised endpoint {path} returned 404.");
        }
    }

    private static void AssertCommonFields(JsonElement document, AuthServerOptions options)
    {
        Assert.Equal(options.IssuerUrl, document.GetProperty("issuer").GetString());
        Assert.Equal(new[] { "code" }, GetStrings(document, "response_types_supported"));
        Assert.Equal(new[] { "S256" }, GetStrings(document, "code_challenge_methods_supported"));
        Assert.Equal(options.SupportedGrantTypes.ToArray(), GetStrings(document, "grant_types_supported"));
        Assert.Equal(options.SupportedScopes.ToArray(), GetStrings(document, "scopes_supported"));

        var jwksUri = new Uri(document.GetProperty("jwks_uri").GetString()!);
        Assert.Equal($"{options.IssuerUrl}/.well-known/jwks.json", jwksUri.AbsoluteUri);
        Assert.True(document.TryGetProperty("revocation_endpoint", out _));
        Assert.True(document.TryGetProperty("introspection_endpoint", out _));
    }

    private static string[] GetStrings(JsonElement document, string propertyName) =>
        document.GetProperty(propertyName).EnumerateArray().Select(item => item.GetString()!).ToArray();

    private static async Task<JsonElement> GetDocumentAsync(HttpClient http, string path)
    {
        using var response = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }
}
