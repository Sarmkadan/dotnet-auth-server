#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Tests;

using FluentAssertions;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Domain.Entities;
using Xunit;

/// <summary>
/// Tests for <see cref="AuthorizationGrantRepository"/> code lookup and atomic redemption.
/// </summary>
public sealed class AuthorizationGrantRepositoryTests
{
    private const string Code = "AbC123-code";

    [Fact]
    public async Task TryMarkAsUsedAsync_FirstCall_ReturnsTrueAndMarksGrantUsed()
    {
        // Arrange
        var repository = new AuthorizationGrantRepository();
        var grant = await repository.CreateAsync(NewGrant("grant-1"));

        // Act
        var redeemed = await repository.TryMarkAsUsedAsync("grant-1");

        // Assert
        redeemed.Should().BeTrue();
        grant.IsUsed.Should().BeTrue();
        grant.UsedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task TryMarkAsUsedAsync_SecondCall_ReturnsFalse()
    {
        // Arrange
        var repository = new AuthorizationGrantRepository();
        await repository.CreateAsync(NewGrant("grant-1"));
        await repository.TryMarkAsUsedAsync("grant-1");

        // Act
        var redeemedAgain = await repository.TryMarkAsUsedAsync("grant-1");

        // Assert
        redeemedAgain.Should().BeFalse();
    }

    [Fact]
    public async Task TryMarkAsUsedAsync_UnknownGrant_ReturnsFalse()
    {
        // Arrange
        var repository = new AuthorizationGrantRepository();

        // Act
        var redeemed = await repository.TryMarkAsUsedAsync("missing-grant");

        // Assert
        redeemed.Should().BeFalse();
    }

    [Fact]
    public async Task TryMarkAsUsedAsync_RevokedGrant_ReturnsFalseAndLeavesGrantUnused()
    {
        // Arrange
        var repository = new AuthorizationGrantRepository();
        var grant = await repository.CreateAsync(NewGrant("grant-1"));
        grant.Revoke();

        // Act
        var redeemed = await repository.TryMarkAsUsedAsync("grant-1");

        // Assert
        redeemed.Should().BeFalse();
        grant.IsUsed.Should().BeFalse();
    }

    [Fact]
    public async Task GetByCodeAsync_CodeDifferingOnlyInCase_ReturnsNull()
    {
        // Arrange
        var repository = new AuthorizationGrantRepository();
        await repository.CreateAsync(NewGrant("grant-1"));

        // Act
        var found = await repository.GetByCodeAsync(Code.ToLowerInvariant());

        // Assert
        found.Should().BeNull();
    }

    private static AuthorizationGrant NewGrant(string grantId) => new()
    {
        GrantId = grantId,
        Code = Code,
        ClientId = "client-1",
        UserId = "user-1",
        RequestedScopes = "openid",
        GrantedScopes = "openid",
        RedirectUri = "https://app.example.com/callback",
        ExpiresAt = DateTime.UtcNow.AddMinutes(5)
    };
}
