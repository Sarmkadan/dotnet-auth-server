#nullable enable

namespace DotnetAuthServer.Tests;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DotnetAuthServer.Caching;
using DotnetAuthServer.Configuration;
using DotnetAuthServer.Handlers;
using DotnetAuthServer.Security;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

/// <summary>
/// Tests for <see cref="JwksHandler"/> which implements the JWKS endpoint per OIDC specification.
/// </summary>
public sealed class JwksHandlerTests
{
    private readonly Mock<ICacheService> _cacheServiceMock = new();
    private readonly Mock<ILogger<JwksHandler>> _loggerMock = new();
    private readonly AuthServerOptions _options;
    private readonly JwksHandler _handler;

    public JwksHandlerTests()
    {
        _options = new AuthServerOptions
        {
            IssuerUrl = "https://auth.example.com",
            JwtSigningKey = "test-key-32-chars-long-123456789012",
            JwtAlgorithm = "HS256"
        };

        _handler = new JwksHandler(_options, _cacheServiceMock.Object, _loggerMock.Object);
    }

    [Fact]
    public async Task GetJwksAsync_CacheHit_ReturnsCachedJwks()
    {
        // Arrange
        var cachedJwks = new JwksResponse
        {
            Keys = new List<JwkKey>
            {
                new JwkKey { Kty = "oct", Kid = "cached-kid", Use = "sig", Alg = "HS256" }
            }
        };
        _cacheServiceMock
            .Setup(c => c.GetAsync<JwksResponse>("jwks", It.IsAny<CancellationToken>()))
            .ReturnsAsync(cachedJwks);

        // Act
        var result = await _handler.GetJwksAsync();

        // Assert
        result.Should().NotBeNull();
        result.Keys.Should().HaveCount(1);
        result.Keys[0].Kid.Should().Be("cached-kid");
        _cacheServiceMock.Verify(c => c.GetAsync<JwksResponse>("jwks", It.IsAny<CancellationToken>()), Times.Once);
        _cacheServiceMock.Verify(c => c.SetAsync(It.IsAny<string>(), It.IsAny<JwksResponse>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetJwksAsync_CacheMiss_GeneratesAndCachesJwks()
    {
        // Arrange
        _cacheServiceMock
            .Setup(c => c.GetAsync<JwksResponse>("jwks", It.IsAny<CancellationToken>()))
            .ReturnsAsync((JwksResponse?)null);

        _cacheServiceMock
            .Setup(c => c.SetAsync("jwks", It.IsAny<JwksResponse>(), TimeSpan.FromHours(24), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Act
        var result = await _handler.GetJwksAsync();

        // Assert
        result.Should().NotBeNull();
        result.Keys.Should().HaveCount(1);
        result.Keys[0].Kty.Should().Be("oct");
        result.Keys[0].Use.Should().Be("sig");
        result.Keys[0].Alg.Should().Be("HS256");
        result.Keys[0].Kid.Should().NotBeNullOrEmpty();
        _cacheServiceMock.Verify(c => c.SetAsync("jwks", It.IsAny<JwksResponse>(), TimeSpan.FromHours(24), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetJwksAsync_CacheMissWithNullCacheService_ReturnsGeneratedJwks()
    {
        // Arrange - use a handler with null cache service
        var handlerWithNullCache = new JwksHandler(_options, new NullCacheService(), _loggerMock.Object);

        // Act
        var result = await handlerWithNullCache.GetJwksAsync();

        // Assert
        result.Should().NotBeNull();
        result.Keys.Should().HaveCount(1);
        result.Keys[0].Kty.Should().Be("oct");
        result.Keys[0].Use.Should().Be("sig");
        result.Keys[0].Alg.Should().Be("HS256");
        result.Keys[0].Kid.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task GetJwksAsync_GeneratedJwks_HasCorrectKeyProperties()
    {
        // Arrange
        _cacheServiceMock
            .Setup(c => c.GetAsync<JwksResponse>("jwks", It.IsAny<CancellationToken>()))
            .ReturnsAsync((JwksResponse?)null);
        _cacheServiceMock
            .Setup(c => c.SetAsync("jwks", It.IsAny<JwksResponse>(), TimeSpan.FromHours(24), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Act
        var result = await _handler.GetJwksAsync();

        // Assert
        var key = result.Keys[0];
        key.Kty.Should().Be("oct");
        key.Use.Should().Be("sig");
        key.Alg.Should().Be("HS256");
        key.Kid.Should().Be(SigningKeyIdentity.GetKeyId(_options.JwtSigningKey));
        key.K.Should().BeNull(); // Symmetric key material is not published
        key.N.Should().BeNull(); // RSA modulus not applicable
        key.E.Should().BeNull(); // RSA exponent not applicable
    }

    [Fact]
    public async Task GetJwksAsync_CancellationToken_PassedToCacheService()
    {
        // Arrange
        var cts = new CancellationTokenSource();
        cts.Cancel();

        _cacheServiceMock
            .Setup(c => c.GetAsync<JwksResponse>("jwks", cts.Token))
            .ReturnsAsync((JwksResponse?)null);

        // Act
        var result = await _handler.GetJwksAsync(cts.Token);

        // Assert - cancellation token is passed through, but method doesn't throw
        // when token is already cancelled (it's passed to cache service)
        result.Should().NotBeNull();
        _cacheServiceMock.Verify(c => c.GetAsync<JwksResponse>("jwks", cts.Token), Times.Once);
    }

    [Fact]
    public async Task IsValidKeyIdAsync_ValidKeyId_ReturnsTrue()
    {
        // Arrange
        var expectedKid = SigningKeyIdentity.GetKeyId(_options.JwtSigningKey);
        var jwks = new JwksResponse
        {
            Keys = new List<JwkKey>
            {
                new JwkKey { Kty = "oct", Kid = expectedKid, Use = "sig", Alg = "HS256" }
            }
        };
        _cacheServiceMock
            .Setup(c => c.GetAsync<JwksResponse>("jwks", It.IsAny<CancellationToken>()))
            .ReturnsAsync(jwks);

        // Act
        var result = await _handler.IsValidKeyIdAsync(expectedKid);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public async Task IsValidKeyIdAsync_InvalidKeyId_ReturnsFalse()
    {
        // Arrange
        var jwks = new JwksResponse
        {
            Keys = new List<JwkKey>
            {
                new JwkKey { Kty = "oct", Kid = "valid-kid", Use = "sig", Alg = "HS256" }
            }
        };
        _cacheServiceMock
            .Setup(c => c.GetAsync<JwksResponse>("jwks", It.IsAny<CancellationToken>()))
            .ReturnsAsync(jwks);

        // Act
        var result = await _handler.IsValidKeyIdAsync("invalid-kid");

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public async Task IsValidKeyIdAsync_EmptyKeyId_ReturnsFalse()
    {
        // Arrange
        var jwks = new JwksResponse
        {
            Keys = new List<JwkKey>
            {
                new JwkKey { Kty = "oct", Kid = "valid-kid", Use = "sig", Alg = "HS256" }
            }
        };
        _cacheServiceMock
            .Setup(c => c.GetAsync<JwksResponse>("jwks", It.IsAny<CancellationToken>()))
            .ReturnsAsync(jwks);

        // Act
        var result = await _handler.IsValidKeyIdAsync("");

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public async Task IsValidKeyIdAsync_NullKeyId_ReturnsFalse()
    {
        // Arrange
        var jwks = new JwksResponse
        {
            Keys = new List<JwkKey>
            {
                new JwkKey { Kty = "oct", Kid = "valid-kid", Use = "sig", Alg = "HS256" }
            }
        };
        _cacheServiceMock
            .Setup(c => c.GetAsync<JwksResponse>("jwks", It.IsAny<CancellationToken>()))
            .ReturnsAsync(jwks);

        // Act
        var result = await _handler.IsValidKeyIdAsync(null!);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public async Task IsValidKeyIdAsync_EmptyJwks_ReturnsFalse()
    {
        // Arrange
        var jwks = new JwksResponse { Keys = new List<JwkKey>() };
        _cacheServiceMock
            .Setup(c => c.GetAsync<JwksResponse>("jwks", It.IsAny<CancellationToken>()))
            .ReturnsAsync(jwks);

        // Act
        var result = await _handler.IsValidKeyIdAsync("any-kid");

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public async Task IsValidKeyIdAsync_CancellationToken_PassedToCacheService()
    {
        // Arrange
        var cts = new CancellationTokenSource();
        cts.Cancel();

        _cacheServiceMock
            .Setup(c => c.GetAsync<JwksResponse>("jwks", cts.Token))
            .ReturnsAsync((JwksResponse?)null);

        // Act
        var result = await _handler.IsValidKeyIdAsync("kid", cts.Token);

        // Assert - cancellation token is passed through, but method doesn't throw
        // when token is already cancelled (it's passed to cache service)
        result.Should().BeFalse();
        _cacheServiceMock.Verify(c => c.GetAsync<JwksResponse>("jwks", cts.Token), Times.Once);
    }

    [Fact]
    public void JwkKey_Properties_CanBeSetAndRetrieved()
    {
        // Arrange & Act
        var key = new JwkKey
        {
            Kty = "RSA",
            Kid = "test-kid",
            Use = "sig",
            Alg = "RS256",
            K = "symmetric-key",
            N = "modulus",
            E = "AQAB"
        };

        // Assert
        key.Kty.Should().Be("RSA");
        key.Kid.Should().Be("test-kid");
        key.Use.Should().Be("sig");
        key.Alg.Should().Be("RS256");
        key.K.Should().Be("symmetric-key");
        key.N.Should().Be("modulus");
        key.E.Should().Be("AQAB");
    }

    [Fact]
    public void JwkKey_DefaultValues_AreNull()
    {
        // Arrange & Act
        var key = new JwkKey();

        // Assert
        key.Kty.Should().BeNull();
        key.Kid.Should().BeNull();
        key.Use.Should().BeNull();
        key.Alg.Should().BeNull();
        key.K.Should().BeNull();
        key.N.Should().BeNull();
        key.E.Should().BeNull();
    }

    [Fact]
    public void JwksResponse_DefaultKeys_IsEmptyList()
    {
        // Arrange & Act
        var response = new JwksResponse();

        // Assert
        response.Keys.Should().NotBeNull();
        response.Keys.Should().BeEmpty();
    }

    [Fact]
    public void JwksResponse_Keys_CanBeSet()
    {
        // Arrange
        var keys = new List<JwkKey>
        {
            new JwkKey { Kty = "oct", Kid = "kid1" },
            new JwkKey { Kty = "oct", Kid = "kid2" }
        };

        // Act
        var response = new JwksResponse { Keys = keys };

        // Assert
        response.Keys.Should().HaveCount(2);
        response.Keys[0].Kid.Should().Be("kid1");
        response.Keys[1].Kid.Should().Be("kid2");
    }

    /// <summary>
    /// Null cache service implementation for testing without cache.
    /// </summary>
    private sealed class NullCacheService : ICacheService
    {
        public Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default) where T : class
            => Task.FromResult<T?>(null);

        public Task SetAsync<T>(string key, T value, TimeSpan? expiration = null, CancellationToken cancellationToken = default) where T : class
            => Task.CompletedTask;

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RemoveByPatternAsync(string pattern, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task ClearAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<T?> GetOrSetAsync<T>(string key, Func<CancellationToken, Task<T?>> factory, TimeSpan? expiration = null, CancellationToken cancellationToken = default) where T : class
            => factory(cancellationToken);
    }
}
