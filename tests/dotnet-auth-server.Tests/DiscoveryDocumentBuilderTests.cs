#nullable enable

namespace DotnetAuthServer.Tests;

using DotnetAuthServer.Configuration;
using DotnetAuthServer.Handlers;
using Xunit;

/// <summary>
/// Pins the conditional advertisement of the device authorization endpoint in the discovery documents.
/// </summary>
public sealed class DiscoveryDocumentBuilderTests
{
    private const string DeviceCodeGrantType = "urn:ietf:params:oauth:grant-type:device_code";
    private const string DeviceAuthorizationEndpoint = "https://auth.example.test/oauth/device_authorization";

    [Fact]
    public void BuildOAuthMetadata_DeviceCodeGrantListed_AdvertisesDeviceAuthorizationEndpoint()
    {
        // Arrange
        var options = new AuthServerOptions
        {
            IssuerUrl = "https://auth.example.test",
            SupportedGrantTypes = ["authorization_code", DeviceCodeGrantType],
        };

        // Act
        var metadata = DiscoveryDocumentBuilder.BuildOAuthMetadata(options);

        // Assert
        Assert.Equal(DeviceAuthorizationEndpoint, metadata["device_authorization_endpoint"]);
    }

    [Fact]
    public void BuildOpenIdConfiguration_DeviceCodeGrantNotListed_OmitsDeviceAuthorizationEndpoint()
    {
        // Arrange
        var options = new AuthServerOptions
        {
            IssuerUrl = "https://auth.example.test",
            SupportedGrantTypes = ["authorization_code"],
        };

        // Act
        var metadata = DiscoveryDocumentBuilder.BuildOpenIdConfiguration(options);

        // Assert
        Assert.False(metadata.ContainsKey("device_authorization_endpoint"));
    }
}
