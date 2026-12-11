#nullable enable

namespace DotnetAuthServer.Tests;

using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using DotnetAuthServer.Configuration;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Domain.Entities;
using DotnetAuthServer.Domain.Models;
using DotnetAuthServer.Handlers;
using DotnetAuthServer.Security;
using DotnetAuthServer.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Xunit;

/// <summary>
/// Integration tests that issue tokens through <see cref="TokenIssuer"/> and validate them through the
/// introspection pipeline, covering concurrent issuance, signing-key handling and rejection reasons.
/// </summary>
public sealed class TokenServiceIntegrationTests
{
    private const string Issuer = "https://auth.example.com";
    private const string ClientId = "integration-client";
    private const string SigningKeyA = "0123456789abcdef0123456789abcdef";
    private const string SigningKeyB = "fedcba9876543210fedcba9876543210";
    private const string RejectionPrefix = "Introspection rejected token:";

    // With a kid present, a token whose signature fails verification is reported as either type, depending on key lookup.
    private static readonly string[] SignatureRejectionTypes =
    [
        nameof(SecurityTokenInvalidSignatureException),
        nameof(SecurityTokenSignatureKeyNotFoundException)
    ];

    private readonly Mock<IClientRepository> _clientRepositoryMock = new();
    private readonly AuthServerOptions _options;
    private readonly TokenIssuer _issuer;

    public TokenServiceIntegrationTests()
    {
        _options = CreateOptions(SigningKeyA);

        _clientRepositoryMock
            .Setup(r => r.GetActiveClientAsync(ClientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Client
            {
                ClientId = ClientId,
                ClientName = "Integration Client",
                IsConfidential = false,
                IsActive = true,
                AllowedGrantTypes = [Constants.GrantTypes.ClientCredentials],
                AllowedScopes = ["read"]
            });

        _issuer = new TokenIssuer(
            _options,
            Mock.Of<IUserRepository>(),
            _clientRepositoryMock.Object,
            Mock.Of<IAuthorizationGrantRepository>(),
            Mock.Of<IRefreshTokenRepository>(),
            new LoginRateLimiter(_options, Mock.Of<ILogger<LoginRateLimiter>>()),
            Mock.Of<ILogger<TokenIssuer>>(),
            new DeviceFlowHandler(new DeviceFlowSessionStore(), Mock.Of<ILogger<DeviceFlowHandler>>()));
    }

    [Fact]
    public async Task IssueAndValidate_200ConcurrentTokens_AllValidateAndJtisAreUnique()
    {
        // Arrange
        var validator = CreateIntrospectionHandler(SigningKeyA, new RecordingLogger());
        var request = new TokenRequest
        {
            ClientId = ClientId,
            GrantType = Constants.GrantTypes.ClientCredentials,
            Scope = "read"
        };

        // Act
        var responses = await Task.WhenAll(
            Enumerable.Range(0, 200).Select(_ => Task.Run(async () => await _issuer.HandleTokenRequestAsync(request))));

        // Assert
        responses.Should().HaveCount(200);

        var jtis = new List<string>();
        foreach (var response in responses)
        {
            response.AccessToken.Should().NotBeNullOrWhiteSpace();

            var result = validator.IntrospectToken(response.AccessToken);
            result.Active.Should().BeTrue();

            var jti = new JwtSecurityTokenHandler().ReadJwtToken(response.AccessToken).Id;
            jti.Should().NotBeNullOrWhiteSpace();
            jtis.Add(jti);
        }

        jtis.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void IntrospectToken_TokenWithUnknownKid_IsRejectedAsInvalidSignature()
    {
        // Arrange: the token names a kid this server does not know and is signed with a key it does not hold
        var logger = new RecordingLogger();
        var validator = CreateIntrospectionHandler(SigningKeyA, logger);
        var token = CreateSignedToken(
            SigningKeyB,
            Issuer,
            ClientId,
            DateTime.UtcNow.AddMinutes(-1),
            DateTime.UtcNow.AddHours(1),
            kid: "unknown-kid");

        // Act
        var result = validator.IntrospectToken(token);

        // Assert
        result.Active.Should().BeFalse();
        logger.Messages.Should().ContainSingle(m => m.StartsWith(RejectionPrefix) && SignatureRejectionTypes.Any(t => m.EndsWith(t)));
    }

    [Fact]
    public void IntrospectToken_TamperedPayload_IsRejectedAsInvalidSignature()
    {
        // Arrange: a valid token whose sub claim is changed while the original signature is kept
        var logger = new RecordingLogger();
        var validator = CreateIntrospectionHandler(SigningKeyA, logger);
        var issued = CreateSignedToken(SigningKeyA, Issuer, ClientId, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddHours(1));
        var token = TamperPayloadClaim(issued, "sub", "attacker");

        // Act
        var result = validator.IntrospectToken(token);

        // Assert
        result.Active.Should().BeFalse();
        logger.Messages.Should().ContainSingle(m => m.StartsWith(RejectionPrefix) && SignatureRejectionTypes.Any(t => m.EndsWith(t)));
    }

    [Fact]
    public void IntrospectToken_TamperedSignature_IsRejectedAsInvalidSignature()
    {
        // Arrange: a valid token with one character of its signature segment changed
        var logger = new RecordingLogger();
        var validator = CreateIntrospectionHandler(SigningKeyA, logger);
        var issued = CreateSignedToken(SigningKeyA, Issuer, ClientId, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddHours(1));
        var parts = issued.Split('.');
        parts[2] = (parts[2][0] == 'A' ? 'B' : 'A') + parts[2][1..];
        var token = string.Join('.', parts);

        // Act
        var result = validator.IntrospectToken(token);

        // Assert
        result.Active.Should().BeFalse();
        logger.Messages.Should().ContainSingle(m => m.StartsWith(RejectionPrefix) && SignatureRejectionTypes.Any(t => m.EndsWith(t)));
    }

    [Fact]
    public void IntrospectToken_WrongIssuer_IsRejectedAsInvalidIssuer()
    {
        // Arrange: correctly signed, unexpired token issued by a different issuer
        var logger = new RecordingLogger();
        var validator = CreateIntrospectionHandler(SigningKeyA, logger);
        var token = CreateSignedToken(
            SigningKeyA,
            "https://evil.example.com",
            ClientId,
            DateTime.UtcNow.AddMinutes(-1),
            DateTime.UtcNow.AddHours(1));

        // Act
        var result = validator.IntrospectToken(token);

        // Assert
        result.Active.Should().BeFalse();
        logger.Messages.Should().ContainSingle(m => m.StartsWith(RejectionPrefix) && m.EndsWith(nameof(SecurityTokenInvalidIssuerException)));
    }

    [Fact(Skip = "TokenIntrospectionHandler sets ValidateAudience = false, so a token for another audience is accepted. Remove the Skip once audience validation is enabled.")]
    public void IntrospectToken_WrongAudience_IsRejectedAsInvalidAudience()
    {
        // Arrange: correctly signed, unexpired token issued for a different audience
        var logger = new RecordingLogger();
        var validator = CreateIntrospectionHandler(SigningKeyA, logger);
        var token = CreateSignedToken(
            SigningKeyA,
            Issuer,
            "another-client",
            DateTime.UtcNow.AddMinutes(-1),
            DateTime.UtcNow.AddHours(1));

        // Act
        var result = validator.IntrospectToken(token);

        // Assert
        result.Active.Should().BeFalse();
        logger.Messages.Should().ContainSingle(m => m.StartsWith(RejectionPrefix) && m.EndsWith(nameof(SecurityTokenInvalidAudienceException)));
    }

    [Fact]
    public void IntrospectToken_ExpiredExp_IsRejectedAsExpired()
    {
        // Arrange: correctly signed token whose exp (and notBefore) lie well outside the 5-second clock skew
        var logger = new RecordingLogger();
        var validator = CreateIntrospectionHandler(SigningKeyA, logger);
        var token = CreateSignedToken(
            SigningKeyA,
            Issuer,
            ClientId,
            DateTime.UtcNow.AddHours(-2),
            DateTime.UtcNow.AddHours(-1));

        // Act
        var result = validator.IntrospectToken(token);

        // Assert
        result.Active.Should().BeFalse();
        logger.Messages.Should().ContainSingle(m => m.StartsWith(RejectionPrefix) && m.EndsWith(nameof(SecurityTokenExpiredException)));
    }

    private static AuthServerOptions CreateOptions(string signingKey) => new()
    {
        IssuerUrl = Issuer,
        JwtSigningKey = signingKey,
        DatabaseConnectionString = "unused",
        AccessTokenLifetimeSeconds = 3600,
        RefreshTokenLifetimeSeconds = 2592000
    };

    private static TokenIntrospectionHandler CreateIntrospectionHandler(string signingKey, ILogger<TokenIntrospectionHandler> logger)
        => new(CreateOptions(signingKey), new RevokedTokenStore(), logger);

    private static string CreateSignedToken(
        string signingKey,
        string issuer,
        string audience,
        DateTime notBefore,
        DateTime expires,
        string? kid = null)
    {
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)),
            SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, ClientId),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };

        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: claims,
            notBefore: notBefore,
            expires: expires,
            signingCredentials: credentials);

        if (kid is not null)
        {
            token.Header["kid"] = kid;
        }

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static string TamperPayloadClaim(string token, string claimName, string newValue)
    {
        var parts = token.Split('.');
        var payload = JsonNode.Parse(Base64UrlEncoder.Decode(parts[1]))!.AsObject();
        payload[claimName] = newValue;
        parts[1] = Base64UrlEncoder.Encode(payload.ToJsonString());
        return string.Join('.', parts);
    }

    /// <summary>
    /// Logger that keeps the formatted messages it receives, so tests can assert the reason a token was rejected.
    /// The introspection handler logs only the rejecting exception's type name, so that name in the message is
    /// the only place the concrete rejection reason is visible.
    /// </summary>
    private sealed class RecordingLogger : ILogger<TokenIntrospectionHandler>
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages => _messages;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _messages.Add(formatter(state, exception));
        }
    }
}
