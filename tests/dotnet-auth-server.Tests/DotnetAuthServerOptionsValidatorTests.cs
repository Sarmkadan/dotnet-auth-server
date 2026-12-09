using System;
using System.Collections.Generic;
using DotnetAuthServer.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace DotnetAuthServer.Tests;

public sealed class DotnetAuthServerOptionsValidatorTests
{
    private const string SigningKeyName = "DotnetAuthServer:AuthServer:JwtSigningKey";
    private const string AlgorithmName = "DotnetAuthServer:AuthServer:JwtAlgorithm";
    private const string AccessName = "DotnetAuthServer:AuthServer:AccessTokenLifetimeSeconds";
    private const string RefreshName = "DotnetAuthServer:AuthServer:RefreshTokenLifetimeSeconds";
    private const string IssuerName = "DotnetAuthServer:AuthServer:IssuerUrl";

    [Fact]
    public void Validate_ValidOptions_Succeeds()
    {
        // Arrange
        var options = CreateValidOptions();

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Validate_NullOptions_ThrowsArgumentNullException()
    {
        // Arrange
        var validator = new DotnetAuthServerOptionsValidator();

        // Act and Assert
        Assert.Throws<ArgumentNullException>(() => validator.Validate(null, null!));
    }

    [Fact]
    public void Validate_AuthServerSectionMissing_FailsWithoutThrowing()
    {
        // Arrange
        var options = new DotnetAuthServerOptions { AuthServer = null! };

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        Assert.True(result.Failed);
        Assert.Contains(result.Failures, f => f.Contains("DotnetAuthServer:AuthServer must be configured"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_IssuerUrlEmpty_FailsNamingIssuerKey(string? issuer)
    {
        // Arrange
        var options = CreateValidOptions();
        options.AuthServer.IssuerUrl = issuer!;

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        AssertFailsWithKey(result, IssuerName);
    }

    [Theory]
    [InlineData("auth.example.com")]
    [InlineData("/relative/path")]
    public void Validate_IssuerUrlNotAbsolute_FailsNamingIssuerKey(string issuer)
    {
        // Arrange
        var options = CreateValidOptions();
        options.AuthServer.IssuerUrl = issuer;

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        AssertFailsWithKey(result, IssuerName);
    }

    [Fact]
    public void Validate_IssuerUrlWithNonHttpScheme_FailsNamingIssuerKey()
    {
        // Arrange
        var options = CreateValidOptions();
        options.AuthServer.IssuerUrl = "ftp://auth.example.com";

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        AssertFailsWithKey(result, IssuerName);
    }

    [Fact]
    public void Validate_SigningKeyNull_FailsNamingSigningKeyKey()
    {
        // Arrange
        var options = CreateValidOptions();
        options.AuthServer.JwtSigningKey = null!;

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        AssertFailsWithKey(result, SigningKeyName);
    }

    [Fact]
    public void Validate_SigningKeyWhitespace_FailsNamingSigningKeyKey()
    {
        // Arrange
        var options = CreateValidOptions();
        options.AuthServer.JwtSigningKey = new string(' ', 32);

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        AssertFailsWithKey(result, SigningKeyName);
    }

    [Fact]
    public void Validate_SigningKeyShorterThan256Bits_FailsNamingSigningKeyKey()
    {
        // Arrange
        var options = CreateValidOptions();
        options.AuthServer.JwtSigningKey = new string('k', 31);

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        AssertFailsWithKey(result, SigningKeyName);
        Assert.Contains(result.Failures!, f => f.Contains("256 bits") && f.Contains("248 bits"));
    }

    [Fact]
    public void Validate_SigningKeyFailure_DoesNotEchoKeyValue()
    {
        // Arrange
        const string shortKey = "short-secret-value";
        var options = CreateValidOptions();
        options.AuthServer.JwtSigningKey = shortKey;

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        Assert.True(result.Failed);
        Assert.DoesNotContain(result.Failures, f => f.Contains(shortKey));
    }

    [Fact]
    public void Validate_SigningKeyLengthMeasuredInUtf8Bytes_SucceedsAt32Bytes()
    {
        // Arrange: 16 characters of U+00E9 are 32 UTF-8 bytes, i.e. exactly 256 bits.
        var options = CreateValidOptions();
        options.AuthServer.JwtSigningKey = new string('é', 16);

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Validate_SigningKeyLengthMeasuredInUtf8Bytes_FailsBelow32Bytes()
    {
        // Arrange: 15 characters of U+00E9 are 30 UTF-8 bytes, which is below 256 bits.
        var options = CreateValidOptions();
        options.AuthServer.JwtSigningKey = new string('é', 15);

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        AssertFailsWithKey(result, SigningKeyName);
    }

    [Fact]
    public void Validate_Hs384WithKeyBelow384Bits_FailsNamingSigningKeyKey()
    {
        // Arrange: HS384 needs 384 bits (48 bytes); a 32-byte key satisfies only HS256.
        var options = CreateValidOptions();
        options.AuthServer.JwtAlgorithm = "HS384";

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        AssertFailsWithKey(result, SigningKeyName);
        Assert.Contains(result.Failures!, f => f.Contains("384 bits"));
    }

    [Fact]
    public void Validate_Hs512WithKeyBelow512Bits_FailsNamingSigningKeyKey()
    {
        // Arrange
        var options = CreateValidOptions();
        options.AuthServer.JwtAlgorithm = "HS512";

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        AssertFailsWithKey(result, SigningKeyName);
    }

    [Fact]
    public void Validate_Hs384WithKeyOf48Bytes_Succeeds()
    {
        // Arrange
        var options = CreateValidOptions();
        options.AuthServer.JwtAlgorithm = "HS384";
        options.AuthServer.JwtSigningKey = new string('k', 48);

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData("RS256")]
    [InlineData("ES256")]
    [InlineData("none")]
    [InlineData("hs256")]
    public void Validate_UnsupportedAlgorithm_FailsNamingAlgorithmKey(string algorithm)
    {
        // Arrange: only HMAC algorithms are backed by the shared-secret JwtSigningKey.
        var options = CreateValidOptions();
        options.AuthServer.JwtAlgorithm = algorithm;

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        AssertFailsWithKey(result, AlgorithmName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Validate_AlgorithmEmpty_FailsNamingAlgorithmKey(string? algorithm)
    {
        // Arrange
        var options = CreateValidOptions();
        options.AuthServer.JwtAlgorithm = algorithm!;

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        AssertFailsWithKey(result, AlgorithmName);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_AccessTokenLifetimeNotPositive_FailsNamingAccessKey(int seconds)
    {
        // Arrange
        var options = CreateValidOptions();
        options.AuthServer.AccessTokenLifetimeSeconds = seconds;

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        AssertFailsWithKey(result, AccessName);
    }

    [Fact]
    public void Validate_RefreshTokenLifetimeNotPositive_FailsNamingRefreshKey()
    {
        // Arrange
        var options = CreateValidOptions();
        options.AuthServer.RefreshTokenLifetimeSeconds = 0;

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        AssertFailsWithKey(result, RefreshName);
    }

    [Fact]
    public void Validate_AccessTokenLifetimeEqualToRefresh_FailsNamingBothKeys()
    {
        // Arrange
        var options = CreateValidOptions();
        options.AuthServer.AccessTokenLifetimeSeconds = 3600;
        options.AuthServer.RefreshTokenLifetimeSeconds = 3600;

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        Assert.True(result.Failed);
        Assert.Contains(result.Failures, f => f.Contains(AccessName) && f.Contains(RefreshName));
    }

    [Fact]
    public void Validate_AccessTokenLifetimeGreaterThanRefresh_FailsNamingBothKeys()
    {
        // Arrange
        var options = CreateValidOptions();
        options.AuthServer.AccessTokenLifetimeSeconds = 7200;
        options.AuthServer.RefreshTokenLifetimeSeconds = 3600;

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        Assert.True(result.Failed);
        Assert.Contains(result.Failures, f => f.Contains(AccessName) && f.Contains(RefreshName));
    }

    [Fact]
    public void Validate_AccessTokenLifetimeOneSecondBelowRefresh_Succeeds()
    {
        // Arrange
        var options = CreateValidOptions();
        options.AuthServer.AccessTokenLifetimeSeconds = 3599;
        options.AuthServer.RefreshTokenLifetimeSeconds = 3600;

        // Act
        var result = new DotnetAuthServerOptionsValidator().Validate(null, options);

        // Assert
        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Options_InvalidSigningKeyInConfiguration_ThrowsNamingTheKeyOnFirstAccess()
    {
        // Arrange: the same wiring Program.cs uses, with a configuration-supplied key that is too short.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DotnetAuthServer:AuthServer:IssuerUrl"] = "https://auth.example.com",
                ["DotnetAuthServer:AuthServer:JwtSigningKey"] = "too-short-for-hs256",
            })
            .Build();
        var services = new ServiceCollection();
        services.AddOptions<DotnetAuthServerOptions>()
            .Bind(configuration.GetSection("DotnetAuthServer"))
            .ValidateDataAnnotations();
        services.AddSingleton<IValidateOptions<DotnetAuthServerOptions>, DotnetAuthServerOptionsValidator>();
        using var provider = services.BuildServiceProvider();

        // Act
        var exception = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<DotnetAuthServerOptions>>().Value);

        // Assert
        Assert.Contains(SigningKeyName, exception.Message);
        Assert.DoesNotContain("too-short-for-hs256", exception.Message);
    }

    private static DotnetAuthServerOptions CreateValidOptions()
    {
        return new DotnetAuthServerOptions
        {
            AuthServer = new AuthServerOptions
            {
                IssuerUrl = "https://auth.example.com",
                JwtSigningKey = new string('k', 32),
                JwtAlgorithm = "HS256",
                AccessTokenLifetimeSeconds = 3600,
                RefreshTokenLifetimeSeconds = 2592000,
            },
        };
    }

    private static void AssertFailsWithKey(ValidateOptionsResult result, string key)
    {
        Assert.True(result.Failed);
        Assert.Contains(result.Failures, f => f.Contains(key));
    }
}
