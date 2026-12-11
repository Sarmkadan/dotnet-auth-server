#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.IntegrationTests;

using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Exercises the device authorization grant (RFC 8628) end to end against the real host with the
/// in-memory stores: initiation, polling, user approval or denial through the verification endpoints,
/// and single-use redemption of the device code.
/// </summary>
public sealed class DeviceFlowIntegrationTests
{
    private const string DeviceClientId = "device-flow-client";
    private const string OtherDeviceClientId = "device-flow-other-client";
    private const string DeviceCodeGrantType = "urn:ietf:params:oauth:grant-type:device_code";

    // The server enforces a minimum poll interval of 5 seconds; wait a little longer before the next poll.
    private static readonly TimeSpan PollIntervalWait = TimeSpan.FromSeconds(5.5);

    [Fact]
    public async Task DeviceFlow_InitiateThenPollWhilePending_ReturnsAuthorizationPending()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        await SeedDeviceClientAsync(factory, DeviceClientId);
        using var http = factory.CreateClient();

        // Act
        using var initiation = await InitiateAsync(http, DeviceClientId);
        var deviceCode = initiation.RootElement.GetProperty("device_code").GetString()!;
        using var poll = await PollAsync(http, DeviceClientId, deviceCode);

        // Assert
        Assert.Equal(600, initiation.RootElement.GetProperty("expires_in").GetInt32());
        Assert.Equal(5, initiation.RootElement.GetProperty("interval").GetInt32());
        Assert.EndsWith("/oauth/device", initiation.RootElement.GetProperty("verification_uri").GetString());
        await AssertOAuthErrorAsync(poll, HttpStatusCode.BadRequest, "authorization_pending");
    }

    [Fact]
    public async Task DeviceFlow_ApprovedByUser_IsRedeemedOnceAndSecondRedeemFails()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        await SeedDeviceClientAsync(factory, DeviceClientId);
        using var http = factory.CreateClient();
        var userToken = await GetUserAccessTokenAsync(factory, http);

        using var initiation = await InitiateAsync(http, DeviceClientId);
        var deviceCode = initiation.RootElement.GetProperty("device_code").GetString()!;
        var userCode = initiation.RootElement.GetProperty("user_code").GetString()!;
        using var pending = await PollAsync(http, DeviceClientId, deviceCode);
        await AssertOAuthErrorAsync(pending, HttpStatusCode.BadRequest, "authorization_pending");

        // Act
        using var approval = await VerifyAsync(http, "approve", userCode, userToken);
        await Task.Delay(PollIntervalWait);
        using var redeem = await PollAsync(http, DeviceClientId, deviceCode);
        using var secondRedeem = await PollAsync(http, DeviceClientId, deviceCode);

        // Assert
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
        Assert.Equal(HttpStatusCode.OK, redeem.StatusCode);
        using var tokens = JsonDocument.Parse(await redeem.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(tokens.RootElement.GetProperty("access_token").GetString()));
        Assert.Equal("Bearer", tokens.RootElement.GetProperty("token_type").GetString());
        Assert.False(string.IsNullOrEmpty(tokens.RootElement.GetProperty("refresh_token").GetString()));
        await AssertOAuthErrorAsync(secondRedeem, HttpStatusCode.BadRequest, "invalid_grant");
    }

    [Fact]
    public async Task DeviceFlow_PollingFasterThanInterval_ReturnsSlowDown()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        await SeedDeviceClientAsync(factory, DeviceClientId);
        using var http = factory.CreateClient();
        using var initiation = await InitiateAsync(http, DeviceClientId);
        var deviceCode = initiation.RootElement.GetProperty("device_code").GetString()!;
        using var first = await PollAsync(http, DeviceClientId, deviceCode);

        // Act
        using var second = await PollAsync(http, DeviceClientId, deviceCode);

        // Assert
        await AssertOAuthErrorAsync(first, HttpStatusCode.BadRequest, "authorization_pending");
        await AssertOAuthErrorAsync(second, HttpStatusCode.BadRequest, "slow_down");
    }

    [Fact]
    public async Task DeviceFlow_DeniedByUser_PollReturnsAccessDenied()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        await SeedDeviceClientAsync(factory, DeviceClientId);
        using var http = factory.CreateClient();
        var userToken = await GetUserAccessTokenAsync(factory, http);

        using var initiation = await InitiateAsync(http, DeviceClientId);
        var deviceCode = initiation.RootElement.GetProperty("device_code").GetString()!;
        var userCode = initiation.RootElement.GetProperty("user_code").GetString()!;
        using var pending = await PollAsync(http, DeviceClientId, deviceCode);
        await AssertOAuthErrorAsync(pending, HttpStatusCode.BadRequest, "authorization_pending");

        // Act
        using var denial = await VerifyAsync(http, "deny", userCode, userToken);
        await Task.Delay(PollIntervalWait);
        using var poll = await PollAsync(http, DeviceClientId, deviceCode);

        // Assert
        Assert.Equal(HttpStatusCode.OK, denial.StatusCode);
        await AssertOAuthErrorAsync(poll, HttpStatusCode.BadRequest, "access_denied");
    }

    [Fact]
    public async Task DeviceFlow_PollByAnotherClient_IsRejectedWithInvalidGrant()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        await SeedDeviceClientAsync(factory, DeviceClientId);
        await SeedDeviceClientAsync(factory, OtherDeviceClientId);
        using var http = factory.CreateClient();
        using var initiation = await InitiateAsync(http, DeviceClientId);
        var deviceCode = initiation.RootElement.GetProperty("device_code").GetString()!;

        // Act
        using var poll = await PollAsync(http, OtherDeviceClientId, deviceCode);

        // Assert
        await AssertOAuthErrorAsync(poll, HttpStatusCode.BadRequest, "invalid_grant");
    }

    [Fact]
    public async Task DeviceFlow_InitiateForClientWithoutDeviceGrant_IsRejectedAsUnauthorizedClient()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        using var http = factory.CreateClient();

        // Act
        using var response = await PostFormAsync(http, "/oauth/device_authorization", new Dictionary<string, string>
        {
            ["client_id"] = AuthServerWebApplicationFactory.ClientId,
        });

        // Assert
        await AssertOAuthErrorAsync(response, HttpStatusCode.Forbidden, "unauthorized_client");
    }

    [Fact]
    public async Task DeviceFlow_VerificationWithoutUserToken_IsUnauthorized()
    {
        // Arrange
        await using var factory = new AuthServerWebApplicationFactory();
        await factory.SeedAsync();
        await SeedDeviceClientAsync(factory, DeviceClientId);
        using var http = factory.CreateClient();
        using var initiation = await InitiateAsync(http, DeviceClientId);
        var userCode = initiation.RootElement.GetProperty("user_code").GetString()!;

        // Act
        using var response = await PostFormAsync(http, "/oauth/device/approve", new Dictionary<string, string>
        {
            ["user_code"] = userCode,
        });

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static async Task SeedDeviceClientAsync(AuthServerWebApplicationFactory factory, string clientId)
    {
        using var scope = factory.Services.CreateScope();
        var clients = scope.ServiceProvider.GetRequiredService<IClientRepository>();
        await clients.CreateAsync(new Client
        {
            ClientId = clientId,
            ClientName = clientId,
            IsConfidential = false,
            IsActive = true,
            AllowedGrantTypes = [DeviceCodeGrantType],
            AllowedScopes = ["openid", "profile"],
        });
    }

    /// <summary>
    /// Obtains an access token for the seeded resource owner through the password grant. Used as the
    /// signed-in user's token when approving or denying a device flow.
    /// </summary>
    private static async Task<string> GetUserAccessTokenAsync(AuthServerWebApplicationFactory factory, HttpClient http)
    {
        using var response = await PostFormAsync(http, "/oauth/token", new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = AuthServerWebApplicationFactory.ClientId,
            ["username"] = AuthServerWebApplicationFactory.Username,
            ["password"] = factory.Password,
            ["scope"] = "openid profile",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("access_token").GetString()!;
    }

    private static async Task<JsonDocument> InitiateAsync(HttpClient http, string clientId)
    {
        using var response = await PostFormAsync(http, "/oauth/device_authorization", new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["scope"] = "openid profile",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static Task<HttpResponseMessage> PollAsync(HttpClient http, string clientId, string deviceCode) =>
        PostFormAsync(http, "/oauth/token", new Dictionary<string, string>
        {
            ["grant_type"] = DeviceCodeGrantType,
            ["client_id"] = clientId,
            ["device_code"] = deviceCode,
        });

    private static async Task<HttpResponseMessage> VerifyAsync(HttpClient http, string action, string userCode, string userToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/oauth/device/{action}")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["user_code"] = userCode }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", userToken);
        return await http.SendAsync(request);
    }

    private static Task<HttpResponseMessage> PostFormAsync(HttpClient http, string path, IDictionary<string, string> form) =>
        http.PostAsync(path, new FormUrlEncodedContent(form));

    private static async Task AssertOAuthErrorAsync(HttpResponseMessage response, HttpStatusCode expectedStatus, string expectedError)
    {
        Assert.Equal(expectedStatus, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(expectedError, document.RootElement.GetProperty("error").GetString());
    }
}
