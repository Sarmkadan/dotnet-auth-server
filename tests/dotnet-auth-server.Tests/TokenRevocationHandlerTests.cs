#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Tests;

using System;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DotnetAuthServer.Configuration;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Domain.Entities;
using DotnetAuthServer.Handlers;
using DotnetAuthServer.Security;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Xunit;

/// <summary>
/// Tests for <see cref="TokenRevocationHandler"/> covering RFC 7009 revocation of refresh tokens and self-issued JWT access tokens,
/// and bulk revocation of a user's refresh tokens.
/// </summary>
public sealed class TokenRevocationHandlerTests
{
    private const string SigningKey = "test-signing-key-for-revocation-tests-0123456789";
    private const string IssuerUrl = "https://auth.test.local";

    private readonly RefreshTokenRepository _refreshTokenRepository = new();
    private readonly AuthorizationGrantRepository _grantRepository = new();
    private readonly RevokedTokenStore _revokedTokenStore = new();
    private readonly AuthServerOptions _options = new()
    {
        IssuerUrl = IssuerUrl,
        JwtSigningKey = SigningKey
    };

    private readonly TokenRevocationHandler _handler;

    /// <summary>
    /// Initializes the handler under test with real in-memory stores.
    /// </summary>
    public TokenRevocationHandlerTests()
    {
        _handler = new TokenRevocationHandler(
            _refreshTokenRepository,
            _grantRepository,
            _revokedTokenStore,
            _options,
            NullLogger<TokenRevocationHandler>.Instance);
    }

    /// <summary>
    /// Tests that a null token is treated as a successful no-op per RFC 7009.
    /// </summary>
    [Fact]
    public async Task RevokeTokenAsync_NullToken_ReturnsSuccessWithoutRevoking()
    {
        // Arrange
        // (no tokens stored)

        // Act
        var result = await _handler.RevokeTokenAsync(null, "refresh_token");

        // Assert
        result.Success.Should().BeTrue();
        result.Revoked.Should().BeFalse();
    }

    /// <summary>
    /// Tests that a whitespace-only token is treated as a successful no-op per RFC 7009.
    /// </summary>
    [Fact]
    public async Task RevokeTokenAsync_WhitespaceToken_ReturnsSuccessWithoutRevoking()
    {
        // Arrange
        // (no tokens stored)

        // Act
        var result = await _handler.RevokeTokenAsync("   ", null);

        // Assert
        result.Success.Should().BeTrue();
        result.Revoked.Should().BeFalse();
    }

    /// <summary>
    /// Tests that a stored refresh token, identified by its SHA-256 hash, is marked revoked (not deleted) and reported as revoked.
    /// </summary>
    [Fact]
    public async Task RevokeTokenAsync_StoredRefreshToken_MarksTokenRevokedAndReturnsRevoked()
    {
        // Arrange
        const string rawToken = "opaque-refresh-token-value";
        var refreshToken = CreateRefreshToken("rt-1", HashToken(rawToken), "user-1");
        await _refreshTokenRepository.CreateAsync(refreshToken);

        // Act
        var result = await _handler.RevokeTokenAsync(rawToken, "refresh_token");

        // Assert
        result.Success.Should().BeTrue();
        result.Revoked.Should().BeTrue();
        var stored = await _refreshTokenRepository.GetByIdAsync("rt-1");
        stored.Should().NotBeNull();
        stored!.IsRevoked.Should().BeTrue();
        stored.RevocationReason.Should().Be(RefreshToken.RevocationEndpointRevocationReason);
    }

    /// <summary>
    /// Tests that revoking a refresh token also revokes its rotated child, which shares the family, per RFC 7009 section 2.1.
    /// </summary>
    [Fact]
    public async Task RevokeTokenAsync_RefreshTokenWithRotatedChild_RevokesChildToo()
    {
        // Arrange
        const string parentRaw = "parent-refresh-token";
        var parent = CreateRefreshToken("rt-parent", HashToken(parentRaw), "user-1");
        await _refreshTokenRepository.CreateAsync(parent);
        var child = parent.CreateRotatedToken("rt-child", HashToken("child-refresh-token"), DateTime.UtcNow.AddDays(30));
        await _refreshTokenRepository.CreateAsync(child);

        // Act
        var result = await _handler.RevokeTokenAsync(parentRaw, "refresh_token");

        // Assert
        result.Revoked.Should().BeTrue();
        (await _refreshTokenRepository.GetByIdAsync("rt-parent"))!.IsRevoked.Should().BeTrue();
        var storedChild = await _refreshTokenRepository.GetByIdAsync("rt-child");
        storedChild!.IsRevoked.Should().BeTrue();
        storedChild.RevocationReason.Should().Be(RefreshToken.RevocationEndpointRevocationReason);
    }

    /// <summary>
    /// Tests that revoking a live token keeps the reuse audit trail intact: an ancestor already revoked by rotation
    /// keeps its rotation reason, and a token in a different family is left untouched.
    /// </summary>
    [Fact]
    public async Task RevokeTokenAsync_FamilyWithRotatedAncestor_KeepsRotationReasonAndSparesOtherFamilies()
    {
        // Arrange
        const string liveRaw = "live-refresh-token";
        var ancestor = CreateRefreshToken("rt-ancestor", HashToken("ancestor-token"), "user-1");
        await _refreshTokenRepository.CreateAsync(ancestor);
        var live = ancestor.CreateRotatedToken("rt-live", HashToken(liveRaw), DateTime.UtcNow.AddDays(30));
        await _refreshTokenRepository.CreateAsync(live);
        ancestor.Revoke(RefreshToken.RotationRevocationReason);

        var otherFamily = CreateRefreshToken("rt-other", HashToken("other-token"), "user-1");
        await _refreshTokenRepository.CreateAsync(otherFamily);

        // Act
        var result = await _handler.RevokeTokenAsync(liveRaw, "refresh_token");

        // Assert
        result.Revoked.Should().BeTrue();
        var storedAncestor = await _refreshTokenRepository.GetByIdAsync("rt-ancestor");
        storedAncestor!.RevocationReason.Should().Be(RefreshToken.RotationRevocationReason);
        (await _refreshTokenRepository.GetByIdAsync("rt-live"))!.IsRevoked.Should().BeTrue();
        (await _refreshTokenRepository.GetByIdAsync("rt-other"))!.IsRevoked.Should().BeFalse();
    }

    /// <summary>
    /// Tests that a token presented to the revocation endpoint by a client other than the issuing client is left
    /// untouched, and that its rotated child is not revoked either.
    /// </summary>
    [Fact]
    public async Task RevokeTokenAsync_OtherClientsToken_LeavesTokenAndChildUntouched()
    {
        // Arrange
        const string rawToken = "other-client-refresh-token";
        var parent = CreateRefreshToken("rt-owned", HashToken(rawToken), "user-1");
        await _refreshTokenRepository.CreateAsync(parent);
        var child = parent.CreateRotatedToken("rt-owned-child", HashToken("owned-child"), DateTime.UtcNow.AddDays(30));
        await _refreshTokenRepository.CreateAsync(child);

        // Act
        var result = await _handler.RevokeTokenAsync(rawToken, "refresh_token", requestingClientId: "some-other-client");

        // Assert
        result.Success.Should().BeTrue();
        result.Revoked.Should().BeFalse();
        (await _refreshTokenRepository.GetByIdAsync("rt-owned"))!.IsRevoked.Should().BeFalse();
        (await _refreshTokenRepository.GetByIdAsync("rt-owned-child"))!.IsRevoked.Should().BeFalse();
    }

    /// <summary>
    /// Tests that a self-issued, valid JWT access token has its jti recorded in the revoked-token store.
    /// </summary>
    [Fact]
    public async Task RevokeTokenAsync_ValidSelfIssuedJwt_AddsJtiToRevokedStore()
    {
        // Arrange
        const string jti = "access-jti-valid";
        var expiresAt = DateTime.UtcNow.AddHours(1);
        var accessToken = CreateJwt(jti, IssuerUrl, SigningKey, DateTime.UtcNow.AddMinutes(-1), expiresAt);

        // Act
        var result = await _handler.RevokeTokenAsync(accessToken, "access_token");

        // Assert
        result.Success.Should().BeTrue();
        result.Revoked.Should().BeTrue();
        (await _revokedTokenStore.IsRevokedAsync(jti)).Should().BeTrue();

        // The stored entry keeps the token's future expiry, so purging expired entries must not remove it.
        await _revokedTokenStore.PurgeExpiredAsync();
        (await _revokedTokenStore.GetCountAsync()).Should().Be(1);
    }

    /// <summary>
    /// Tests that an already-expired but correctly signed JWT is still accepted for revocation,
    /// and that its past expiry is recorded so the entry can be purged.
    /// </summary>
    [Fact]
    public async Task RevokeTokenAsync_ExpiredButCorrectlySignedJwt_IsStillRevoked()
    {
        // Arrange
        const string jti = "access-jti-expired";
        var expiresAt = DateTime.UtcNow.AddHours(-1);
        var accessToken = CreateJwt(jti, IssuerUrl, SigningKey, expiresAt.AddHours(-1), expiresAt);

        // Act
        var result = await _handler.RevokeTokenAsync(accessToken, "access_token");

        // Assert
        result.Success.Should().BeTrue();
        result.Revoked.Should().BeTrue();
        (await _revokedTokenStore.GetCountAsync()).Should().Be(1);

        await _revokedTokenStore.PurgeExpiredAsync();
        (await _revokedTokenStore.GetCountAsync()).Should().Be(0);
    }

    /// <summary>
    /// Tests that a JWT signed with a different key is not treated as a revocable access token.
    /// </summary>
    [Fact]
    public async Task RevokeTokenAsync_JwtSignedWithDifferentKey_IsNotRecorded()
    {
        // Arrange
        const string jti = "access-jti-wrong-key";
        var accessToken = CreateJwt(
            jti,
            IssuerUrl,
            "a-completely-different-signing-key-0123456789",
            DateTime.UtcNow.AddMinutes(-1),
            DateTime.UtcNow.AddHours(1));

        // Act
        var result = await _handler.RevokeTokenAsync(accessToken, "access_token");

        // Assert
        result.Success.Should().BeTrue();
        result.Revoked.Should().BeFalse();
        (await _revokedTokenStore.GetCountAsync()).Should().Be(0);
        (await _revokedTokenStore.IsRevokedAsync(jti)).Should().BeFalse();
    }

    /// <summary>
    /// Tests that a JWT carrying a foreign issuer is not treated as a revocable access token,
    /// even when it is signed with the server's key.
    /// </summary>
    [Fact]
    public async Task RevokeTokenAsync_JwtWithForeignIssuer_IsNotRecorded()
    {
        // Arrange
        const string jti = "access-jti-foreign-issuer";
        var accessToken = CreateJwt(
            jti,
            "https://evil.example.com",
            SigningKey,
            DateTime.UtcNow.AddMinutes(-1),
            DateTime.UtcNow.AddHours(1));

        // Act
        var result = await _handler.RevokeTokenAsync(accessToken, "access_token");

        // Assert
        result.Success.Should().BeTrue();
        result.Revoked.Should().BeFalse();
        (await _revokedTokenStore.GetCountAsync()).Should().Be(0);
        (await _revokedTokenStore.IsRevokedAsync(jti)).Should().BeFalse();
    }

    /// <summary>
    /// Tests that an opaque string matching no stored token returns success without revoking anything.
    /// </summary>
    [Fact]
    public async Task RevokeTokenAsync_UnknownOpaqueToken_ReturnsSuccessWithoutRevoking()
    {
        // Arrange
        const string unknownToken = "not-a-stored-token";

        // Act
        var result = await _handler.RevokeTokenAsync(unknownToken, "refresh_token");

        // Assert
        result.Success.Should().BeTrue();
        result.Revoked.Should().BeFalse();
        (await _revokedTokenStore.GetCountAsync()).Should().Be(0);
    }

    /// <summary>
    /// Tests that a failing repository does not leak an error to the caller; the response stays successful
    /// to prevent token enumeration.
    /// </summary>
    [Fact]
    public async Task RevokeTokenAsync_RepositoryThrows_StillReturnsSuccess()
    {
        // Arrange
        var failingRepository = new Mock<IRefreshTokenRepository>();
        failingRepository
            .Setup(r => r.GetByTokenHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("storage unavailable"));

        var handler = new TokenRevocationHandler(
            failingRepository.Object,
            _grantRepository,
            _revokedTokenStore,
            _options,
            NullLogger<TokenRevocationHandler>.Instance);

        // Act
        var result = await handler.RevokeTokenAsync("some-token", "refresh_token");

        // Assert
        result.Success.Should().BeTrue();
        result.Revoked.Should().BeFalse();
    }

    /// <summary>
    /// Tests that an empty user ID is rejected.
    /// </summary>
    [Fact]
    public async Task RevokeUserTokensAsync_EmptyUserId_ReturnsFailure()
    {
        // Arrange
        // (no tokens stored)

        // Act
        var result = await _handler.RevokeUserTokensAsync("   ");

        // Assert
        result.Success.Should().BeFalse();
        result.Revoked.Should().BeFalse();
        result.Error.Should().NotBeNullOrEmpty();
    }

    /// <summary>
    /// Tests that revoking a user's tokens revokes every refresh token of that user and leaves other users' tokens intact.
    /// </summary>
    [Fact]
    public async Task RevokeUserTokensAsync_ValidUser_RevokesOnlyThatUsersTokens()
    {
        // Arrange
        await _refreshTokenRepository.CreateAsync(CreateRefreshToken("rt-a1", HashToken("a1"), "user-a"));
        await _refreshTokenRepository.CreateAsync(CreateRefreshToken("rt-a2", HashToken("a2"), "user-a"));
        await _refreshTokenRepository.CreateAsync(CreateRefreshToken("rt-b1", HashToken("b1"), "user-b"));

        // Act
        var result = await _handler.RevokeUserTokensAsync("user-a");

        // Assert
        result.Success.Should().BeTrue();
        result.Revoked.Should().BeTrue();

        var userATokens = new[]
        {
            await _refreshTokenRepository.GetByIdAsync("rt-a1"),
            await _refreshTokenRepository.GetByIdAsync("rt-a2")
        };
        userATokens.Should().AllSatisfy(t =>
        {
            t.Should().NotBeNull();
            t!.IsRevoked.Should().BeTrue();
        });

        var userBToken = await _refreshTokenRepository.GetByIdAsync("rt-b1");
        userBToken.Should().NotBeNull();
        userBToken!.IsRevoked.Should().BeFalse();
    }

    private static RefreshToken CreateRefreshToken(string tokenId, string tokenHash, string userId) =>
        new()
        {
            TokenId = tokenId,
            TokenHash = tokenHash,
            ClientId = "test-client",
            UserId = userId,
            GrantedScopes = "openid profile",
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        };

    /// <summary>
    /// Hashes a token the same way <c>TokenIssuer</c> stores refresh tokens (SHA-256, base64).
    /// </summary>
    private static string HashToken(string token) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string CreateJwt(string jti, string issuer, string signingKey, DateTime notBefore, DateTime expires)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey));
        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: "test-client",
            claims: [new Claim(JwtRegisteredClaimNames.Jti, jti), new Claim(JwtRegisteredClaimNames.Sub, "user-1")],
            notBefore: notBefore,
            expires: expires,
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
