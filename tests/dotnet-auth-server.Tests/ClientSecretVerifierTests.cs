using FluentAssertions;
using DotnetAuthServer.Security;
using Xunit;

/// <summary>
/// Tests for the ClientSecretVerifier class.
/// </summary>
public sealed class ClientSecretVerifierTests
{
    /// <summary>
    /// Tests that the correct secret matches its stored hash.
    /// </summary>
    [Fact]
    public void Verify_CorrectSecret_ReturnsTrue()
    {
        // Arrange
        const string secret = "correct-secret-value";
        var storedHash = ClientSecretVerifier.Hash(secret);

        // Act
        var result = ClientSecretVerifier.Verify(secret, storedHash);

        // Assert
        result.Should().BeTrue();
    }

    /// <summary>
    /// Tests that a wrong secret of the same length as the correct one is rejected.
    /// </summary>
    [Fact]
    public void Verify_WrongSecretOfEqualLength_ReturnsFalse()
    {
        // Arrange
        var storedHash = ClientSecretVerifier.Hash("correct-secret");

        // Act
        var result = ClientSecretVerifier.Verify("correct-secreT", storedHash);

        // Assert
        result.Should().BeFalse();
    }

    /// <summary>
    /// Tests that an empty secret is rejected even when the stored hash is valid.
    /// </summary>
    [Fact]
    public void Verify_EmptySecret_ReturnsFalse()
    {
        // Arrange
        var storedHash = ClientSecretVerifier.Hash("correct-secret");

        // Act
        var result = ClientSecretVerifier.Verify(string.Empty, storedHash);

        // Assert
        result.Should().BeFalse();
    }

    /// <summary>
    /// Tests that a stored hash that is not valid Base64 returns false without throwing.
    /// </summary>
    [Fact]
    public void Verify_MalformedBase64Hash_ReturnsFalseWithoutThrowing()
    {
        // Arrange
        const string malformedHash = "not*valid*base64!";

        // Act
        var result = ClientSecretVerifier.Verify("any-secret", malformedHash);

        // Assert
        result.Should().BeFalse();
    }
}
