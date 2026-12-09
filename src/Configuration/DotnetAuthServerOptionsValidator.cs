#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Configuration;

using System.Text;
using Microsoft.Extensions.Options;

/// <summary>
/// Validates the <c>DotnetAuthServer:AuthServer</c> section at host startup: issuer, JWT signing key and
/// token lifetimes. Every failure names the configuration key to correct. The signing key value is never
/// included in a message.
/// </summary>
public sealed class DotnetAuthServerOptionsValidator : IValidateOptions<DotnetAuthServerOptions>
{
    private const string AuthServerKeyPrefix = "DotnetAuthServer:AuthServer";

    private static readonly IReadOnlyDictionary<string, int> RequiredSigningKeyBitsByAlgorithm =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["HS256"] = 256,
            ["HS384"] = 384,
            ["HS512"] = 512,
        };

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, DotnetAuthServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.AuthServer is null)
        {
            return ValidateOptionsResult.Fail($"{AuthServerKeyPrefix} must be configured.");
        }

        var errors = new List<string>();
        ValidateIssuer(options.AuthServer, errors);
        ValidateSigningKey(options.AuthServer, errors);
        ValidateTokenLifetimes(options.AuthServer, errors);

        return errors.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(errors);
    }

    private static void ValidateIssuer(AuthServerOptions authServer, List<string> errors)
    {
        const string key = AuthServerKeyPrefix + ":IssuerUrl";

        if (string.IsNullOrWhiteSpace(authServer.IssuerUrl))
        {
            errors.Add($"{key} must be set to an absolute http or https URI.");
            return;
        }

        if (!Uri.TryCreate(authServer.IssuerUrl, UriKind.Absolute, out var issuer)
            || (issuer.Scheme != Uri.UriSchemeHttp && issuer.Scheme != Uri.UriSchemeHttps))
        {
            errors.Add($"{key} must be a valid absolute http or https URI.");
        }
    }

    private static void ValidateSigningKey(AuthServerOptions authServer, List<string> errors)
    {
        const string keyName = AuthServerKeyPrefix + ":JwtSigningKey";
        const string algorithmName = AuthServerKeyPrefix + ":JwtAlgorithm";

        if (string.IsNullOrWhiteSpace(authServer.JwtAlgorithm))
        {
            errors.Add($"{algorithmName} must be set to one of: {string.Join(", ", RequiredSigningKeyBitsByAlgorithm.Keys)}.");
        }
        else if (!RequiredSigningKeyBitsByAlgorithm.ContainsKey(authServer.JwtAlgorithm))
        {
            errors.Add($"{algorithmName} '{authServer.JwtAlgorithm}' is not supported. JwtSigningKey is a shared secret, so only HMAC algorithms are accepted: {string.Join(", ", RequiredSigningKeyBitsByAlgorithm.Keys)}.");
        }

        if (string.IsNullOrWhiteSpace(authServer.JwtSigningKey))
        {
            errors.Add($"{keyName} must be set. Supply it from the environment outside local development.");
        }
        else if (!string.IsNullOrWhiteSpace(authServer.JwtAlgorithm)
            && RequiredSigningKeyBitsByAlgorithm.TryGetValue(authServer.JwtAlgorithm, out var requiredBits))
        {
            // Measured in UTF-8 bytes, the same encoding the JWT signing code uses for the key.
            var actualBits = Encoding.UTF8.GetByteCount(authServer.JwtSigningKey) * 8;
            if (actualBits < requiredBits)
            {
                errors.Add($"{keyName} must be at least {requiredBits} bits for {authServer.JwtAlgorithm}, but is {actualBits} bits.");
            }
        }
    }

    private static void ValidateTokenLifetimes(AuthServerOptions authServer, List<string> errors)
    {
        const string accessName = AuthServerKeyPrefix + ":AccessTokenLifetimeSeconds";
        const string refreshName = AuthServerKeyPrefix + ":RefreshTokenLifetimeSeconds";

        if (authServer.AccessTokenLifetimeSeconds <= 0)
        {
            errors.Add($"{accessName} must be greater than 0, but was {authServer.AccessTokenLifetimeSeconds}.");
        }

        if (authServer.RefreshTokenLifetimeSeconds <= 0)
        {
            errors.Add($"{refreshName} must be greater than 0, but was {authServer.RefreshTokenLifetimeSeconds}.");
        }
        else if (authServer.AccessTokenLifetimeSeconds >= authServer.RefreshTokenLifetimeSeconds)
        {
            errors.Add($"{accessName} ({authServer.AccessTokenLifetimeSeconds}) must be less than {refreshName} ({authServer.RefreshTokenLifetimeSeconds}).");
        }
    }
}
