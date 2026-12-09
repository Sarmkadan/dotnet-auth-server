#nullable enable

namespace DotnetAuthServer.IntegrationTests;

using System.Net;
using System.Net.Http;
using System.Text.Json;
using DotnetAuthServer.Domain.Entities;
using Xunit;

/// <summary>
/// End-to-end refresh token rotation through the real /oauth/token endpoint, using the in-memory
/// user and token stores. Each test starts its own host so rate-limit and store state never leak.
/// </summary>
public sealed class RefreshTokenRotationTests
{
    // The clock-skew tolerance is 300 s by default; expiring by an hour is always beyond it.
    private static readonly TimeSpan WellPastExpiry = TimeSpan.FromHours(1);

    [Fact]
    public async Task PasswordGrant_ThenRefresh_IssuesNewAccessAndRefreshTokens()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        using var http = factory.CreateClient();

        // Act
        var issued = await RequestPasswordGrantAsync(http, factory);
        var rotated = await RefreshAsync(http, issued.RefreshToken);

        // Assert
        Assert.False(string.IsNullOrEmpty(issued.AccessToken));
        Assert.False(string.IsNullOrEmpty(issued.RefreshToken));
        Assert.False(string.IsNullOrEmpty(rotated.AccessToken));
        Assert.NotEqual(issued.AccessToken, rotated.AccessToken);
        Assert.False(string.IsNullOrEmpty(rotated.RefreshToken));
        Assert.NotEqual(issued.RefreshToken, rotated.RefreshToken);
    }

    [Fact]
    public async Task RefreshWithRotatedToken_IsRejected_AndRevokesWholeFamily()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        using var http = factory.CreateClient();

        var first = await RequestPasswordGrantAsync(http, factory);
        var second = await RefreshAsync(http, first.RefreshToken);

        // Act: replay the token that rotation already replaced
        using var replay = await PostRefreshAsync(http, first.RefreshToken);

        // Assert: the replayed token is rejected with invalid_grant
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Equal("invalid_grant", (await ReadErrorAsync(replay)).Error);

        // Assert: the rotated-away token is revoked for the rotation, and the whole family is dead
        var tokens = await factory.GetRefreshTokensAsync();
        Assert.Equal(2, tokens.Count);
        Assert.All(tokens, t => Assert.True(t.IsRevoked));
        Assert.Single(tokens.Select(t => t.FamilyId).Distinct());

        var replaced = Assert.Single(tokens, t => t.Version == 1);
        Assert.Equal(RefreshToken.RotationRevocationReason, replaced.RevocationReason);

        var newest = Assert.Single(tokens, t => t.Version == 2);
        Assert.Equal(RefreshToken.ReuseRevocationReason, newest.RevocationReason);

        // Assert: the legitimate client's newest token no longer works either
        using var newestAttempt = await PostRefreshAsync(http, second.RefreshToken);
        Assert.Equal(HttpStatusCode.BadRequest, newestAttempt.StatusCode);
        Assert.Equal("invalid_grant", (await ReadErrorAsync(newestAttempt)).Error);
    }

    [Fact]
    public async Task ReuseDetection_LeavesOtherAuthorizationFamiliesIntact()
    {
        // Arrange: two independent authorizations for the same user and client
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        using var http = factory.CreateClient();

        var familyA = await RequestPasswordGrantAsync(http, factory);
        await RefreshAsync(http, familyA.RefreshToken);
        var familyB = await RequestPasswordGrantAsync(http, factory);

        // Act: reuse a rotated token from family A
        using var replay = await PostRefreshAsync(http, familyA.RefreshToken);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);

        // Assert: family A (the one containing the reuse-revoked token) is fully revoked
        var tokens = await factory.GetRefreshTokensAsync();
        var reusedFamilyId = Assert.Single(tokens, t => t.RevocationReason == RefreshToken.ReuseRevocationReason).FamilyId;
        Assert.All(tokens.Where(t => t.FamilyId == reusedFamilyId), t => Assert.True(t.IsRevoked));

        // Assert: family B is untouched and its live token still refreshes
        var otherFamilyLive = tokens.Where(t => t.FamilyId != reusedFamilyId && !t.IsRevoked).ToList();
        Assert.Single(otherFamilyLive);

        var familyBRotated = await RefreshAsync(http, familyB.RefreshToken);
        Assert.False(string.IsNullOrEmpty(familyBRotated.RefreshToken));
    }

    [Fact]
    public async Task RefreshWithExpiredToken_IsRejected_WithClearExpiredError()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        using var http = factory.CreateClient();

        var issued = await RequestPasswordGrantAsync(http, factory);
        await factory.ExpireRefreshTokensAsync(WellPastExpiry);

        // Act
        using var response = await PostRefreshAsync(http, issued.RefreshToken);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await ReadErrorAsync(response);
        Assert.Equal("invalid_grant", error.Error);
        Assert.Equal("Refresh token has expired.", error.Description);
    }

    private static async Task<TokenPair> RequestPasswordGrantAsync(HttpClient http, AuthServerWebApplicationFactory factory)
    {
        using var response = await http.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = AuthServerWebApplicationFactory.ClientId,
            ["username"] = AuthServerWebApplicationFactory.Username,
            ["password"] = factory.Password,
            ["scope"] = "openid profile",
        }));

        Assert.True(response.IsSuccessStatusCode, $"Password grant failed with {(int)response.StatusCode}");
        return await ReadTokenPairAsync(response);
    }

    private static async Task<TokenPair> RefreshAsync(HttpClient http, string refreshToken)
    {
        using var response = await PostRefreshAsync(http, refreshToken);

        Assert.True(response.IsSuccessStatusCode, $"Refresh failed with {(int)response.StatusCode}");
        return await ReadTokenPairAsync(response);
    }

    private static Task<HttpResponseMessage> PostRefreshAsync(HttpClient http, string refreshToken)
        => http.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = AuthServerWebApplicationFactory.ClientId,
            ["refresh_token"] = refreshToken,
        }));

    private static async Task<TokenPair> ReadTokenPairAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        return new TokenPair(
            root.GetProperty("access_token").GetString()!,
            root.GetProperty("refresh_token").GetString()!);
    }

    private static async Task<OAuthError> ReadErrorAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        return new OAuthError(
            root.GetProperty("error").GetString()!,
            root.TryGetProperty("error_description", out var description) ? description.GetString() : null);
    }

    private sealed record TokenPair(string AccessToken, string RefreshToken);

    private sealed record OAuthError(string Error, string? Description);
}
