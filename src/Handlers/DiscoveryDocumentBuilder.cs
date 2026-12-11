#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Handlers;

using DotnetAuthServer.Configuration;

/// <summary>
/// Builds the discovery documents served at <c>/.well-known/oauth-authorization-server</c> (RFC 8414) and
/// <c>/.well-known/openid-configuration</c> (OpenID Connect Discovery). Both documents are built from one
/// field set so the shared values cannot drift apart. Only features the server implements are advertised.
/// </summary>
public static class DiscoveryDocumentBuilder
{
    /// <summary>
    /// Builds the RFC 8414 authorization server metadata document.
    /// </summary>
    /// <param name="options">Server options supplying the issuer URL, scopes and grant types.</param>
    /// <returns>A dictionary of metadata fields, ready to serialize as JSON.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    public static IDictionary<string, object> BuildOAuthMetadata(AuthServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return BuildCommonFields(options);
    }

    /// <summary>
    /// Builds the OpenID Connect discovery document: the shared OAuth fields plus the OIDC-only fields.
    /// </summary>
    /// <param name="options">Server options supplying the issuer URL, scopes and grant types.</param>
    /// <returns>A dictionary of metadata fields, ready to serialize as JSON.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    public static IDictionary<string, object> BuildOpenIdConfiguration(AuthServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var document = BuildCommonFields(options);
        document["subject_types_supported"] = new[] { "public" };
        document["id_token_signing_alg_values_supported"] = new[] { "HS256" };
        return document;
    }

    private static Dictionary<string, object> BuildCommonFields(AuthServerOptions options)
    {
        var issuer = options.IssuerUrl;
        var document = new Dictionary<string, object>
        {
            ["issuer"] = issuer,
            ["authorization_endpoint"] = $"{issuer}/oauth/authorize",
            ["token_endpoint"] = $"{issuer}/oauth/token",
            ["revocation_endpoint"] = $"{issuer}/oauth/revoke",
            ["introspection_endpoint"] = $"{issuer}/oauth/introspect",
            ["userinfo_endpoint"] = $"{issuer}/oauth/userinfo",
            ["jwks_uri"] = $"{issuer}/.well-known/jwks.json",
            ["registration_endpoint"] = $"{issuer}/register",
            ["scopes_supported"] = options.SupportedScopes.ToArray(),
            ["response_types_supported"] = new[] { Constants.ResponseTypes.Code },
            ["grant_types_supported"] = options.SupportedGrantTypes.ToArray(),
            ["token_endpoint_auth_methods_supported"] = new[] { "client_secret_basic", "client_secret_post", "none" },
            ["code_challenge_methods_supported"] = new[] { Constants.PkceChallengeMethods.S256 },
        };

        if (options.SupportsGrantType(Constants.GrantTypes.DeviceCode))
            document["device_authorization_endpoint"] = $"{issuer}/oauth/device_authorization";

        return document;
    }
}
