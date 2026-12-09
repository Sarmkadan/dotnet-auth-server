#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Diagnostics;

using System.Diagnostics;
using System.Diagnostics.Metrics;

/// <summary>
/// OpenTelemetry-compatible instrumentation for the authorization server, built on the in-box
/// <see cref="Meter"/> and <see cref="ActivitySource"/> APIs (no exporter dependency).
/// Subscribe with <c>AddMeter(AuthServerTelemetry.MeterName)</c> and <c>AddSource(AuthServerTelemetry.ActivitySourceName)</c>.
/// </summary>
public static class AuthServerTelemetry
{
    /// <summary>Name of the meter that exposes the counters in this class.</summary>
    public const string MeterName = "DotnetAuthServer";

    /// <summary>Name of the activity source that emits token request spans.</summary>
    public const string ActivitySourceName = "DotnetAuthServer";

    /// <summary>Tag value used when a token request names a grant type the server does not support.</summary>
    public const string UnknownGrantType = "unknown";

    private static readonly Meter Meter = new(MeterName, "1.0.0");

    /// <summary>
    /// Activity source for token request spans. Spans are only created when a listener is attached.
    /// </summary>
    public static readonly ActivitySource ActivitySource = new(ActivitySourceName, "1.0.0");

    /// <summary>
    /// Tokens issued by successful token requests. Tag: <c>grant_type</c> (authorization_code, refresh_token, client_credentials, password).
    /// </summary>
    public static readonly Counter<long> TokensIssued =
        Meter.CreateCounter<long>("auth.tokens.issued", "{token}", "Tokens issued by successful token requests.");

    /// <summary>
    /// Failed token requests. Tag: <c>error_code</c> (the OAuth error code returned to the client).
    /// </summary>
    public static readonly Counter<long> GrantsFailed =
        Meter.CreateCounter<long>("auth.grants.failed", "{request}", "Token requests that ended in an error response.");

    /// <summary>
    /// MFA verification attempts. Tag: <c>outcome</c> (success, invalid_code, rate_limited, error).
    /// </summary>
    public static readonly Counter<long> MfaChallenges =
        Meter.CreateCounter<long>("auth.mfa.challenges", "{challenge}", "MFA verification attempts by outcome.");

    /// <summary>
    /// Maps a requested grant type onto a bounded tag value so that arbitrary client input never becomes a metric dimension.
    /// </summary>
    /// <param name="grantType">The grant type from the token request; may be <see langword="null"/>.</param>
    /// <returns>The grant type if it is one the server supports; otherwise <see cref="UnknownGrantType"/>.</returns>
    public static string NormalizeGrantType(string? grantType) => grantType switch
    {
        "authorization_code" or "refresh_token" or "client_credentials" or "password" => grantType,
        _ => UnknownGrantType
    };
}
