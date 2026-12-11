#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Security;

using System.Net;
using System.Text;
using DotnetAuthServer.Configuration;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Domain.Entities;
using DotnetAuthServer.Services;

/// <summary>
/// Authenticates the client that calls the token, introspection or revocation endpoint (RFC 6749 section 2.3).
/// Credentials come either from an HTTP Basic Authorization header or from the client_id and client_secret
/// form fields, never from both.
/// </summary>
public sealed class ClientAuthenticator
{
    private const string BasicPrefix = "Basic ";

    private readonly IClientRepository _clientRepository;
    private readonly ITokenIssuer _tokenIssuer;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClientAuthenticator"/> class.
    /// </summary>
    /// <param name="clientRepository">Repository used to look up active clients.</param>
    /// <param name="tokenIssuer">Issuer whose <c>ValidateClientSecret</c> checks confidential clients' secrets.</param>
    public ClientAuthenticator(IClientRepository clientRepository, ITokenIssuer tokenIssuer)
    {
        _clientRepository = clientRepository;
        _tokenIssuer = tokenIssuer;
    }

    /// <summary>
    /// Resolves and verifies the calling client's credentials.
    /// </summary>
    /// <param name="request">The HTTP request whose Authorization header is inspected.</param>
    /// <param name="formClientId">The client_id form field, or <see langword="null"/> when absent.</param>
    /// <param name="formClientSecret">The client_secret form field, or <see langword="null"/> when absent.</param>
    /// <param name="requireCredentials">
    /// When <see langword="true"/>, a request that carries no credentials fails with <c>invalid_client</c>.
    /// When <see langword="false"/>, it returns a result with no client and no error so the caller can decide.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the client lookup.</param>
    /// <returns>
    /// A successful result carrying the verified client and credentials, a result with no client and no error
    /// when no credentials were presented and they were not required, or a failure result with
    /// <c>invalid_request</c> (both methods used) or <c>invalid_client</c> (missing, malformed, unknown,
    /// inactive or wrong credentials).
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    public async Task<ClientAuthenticationResult> AuthenticateAsync(
        HttpRequest request,
        string? formClientId,
        string? formClientSecret,
        bool requireCredentials,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var authorization = request.Headers.Authorization.ToString();
        var presentedBasic = authorization.StartsWith(BasicPrefix, StringComparison.OrdinalIgnoreCase);
        var presentedForm = !string.IsNullOrEmpty(formClientId) || !string.IsNullOrEmpty(formClientSecret);

        if (presentedBasic && presentedForm)
        {
            return ClientAuthenticationResult.Failed(
                Constants.ErrorCodes.InvalidRequest,
                "Use only one client authentication method: HTTP Basic or request body parameters");
        }

        string? clientId;
        string? clientSecret;

        if (presentedBasic)
        {
            if (!TryParseBasicCredentials(authorization, out clientId, out clientSecret))
                return ClientAuthenticationResult.Failed(Constants.ErrorCodes.InvalidClient, "Malformed HTTP Basic client credentials");
        }
        else if (presentedForm)
        {
            clientId = formClientId;
            clientSecret = formClientSecret;
        }
        else
        {
            return requireCredentials
                ? ClientAuthenticationResult.Failed(Constants.ErrorCodes.InvalidClient, "Client authentication is required")
                : ClientAuthenticationResult.NotPresented;
        }

        if (string.IsNullOrEmpty(clientId))
            return ClientAuthenticationResult.Failed(Constants.ErrorCodes.InvalidClient, "client_id is required");

        var client = await _clientRepository.GetActiveClientAsync(clientId, cancellationToken);
        if (client is null || !_tokenIssuer.ValidateClientSecret(client, clientSecret))
            return ClientAuthenticationResult.Failed(Constants.ErrorCodes.InvalidClient, "Client authentication failed");

        return ClientAuthenticationResult.Authenticated(clientId, clientSecret, client);
    }

    /// <summary>
    /// Decodes an HTTP Basic credentials header value. Per RFC 6749 section 2.3.1 the client id and secret are
    /// form-urlencoded before being joined with a colon and base64-encoded, so each part is URL-decoded here.
    /// </summary>
    /// <param name="authorization">The full Authorization header value beginning with "Basic ".</param>
    /// <param name="clientId">The decoded client id, or <see langword="null"/> when the header is malformed.</param>
    /// <param name="clientSecret">The decoded client secret, or <see langword="null"/> when the header is malformed.</param>
    /// <returns><see langword="true"/> when the value is valid base64 containing a colon; otherwise <see langword="false"/>.</returns>
    private static bool TryParseBasicCredentials(string authorization, out string? clientId, out string? clientSecret)
    {
        clientId = null;
        clientSecret = null;

        string decoded;
        try
        {
            var encoded = authorization.Substring(BasicPrefix.Length).Trim();
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        }
        catch (FormatException)
        {
            return false;
        }

        var separator = decoded.IndexOf(':');
        if (separator < 0)
            return false;

        clientId = WebUtility.UrlDecode(decoded[..separator]);
        clientSecret = WebUtility.UrlDecode(decoded[(separator + 1)..]);
        return true;
    }
}

/// <summary>
/// Outcome of <see cref="ClientAuthenticator.AuthenticateAsync"/>. Exactly one of three shapes is produced:
/// authenticated (<see cref="Client"/> is set), not presented (no client and no error), or failed
/// (<see cref="ErrorCode"/> and <see cref="ErrorDescription"/> are set).
/// </summary>
public sealed record ClientAuthenticationResult
{
    /// <summary>
    /// Gets the client id resolved from the Basic header or the form, or <see langword="null"/> when none was presented.
    /// </summary>
    public string? ClientId { get; private init; }

    /// <summary>
    /// Gets the client secret presented with the request, or <see langword="null"/> when none was presented.
    /// </summary>
    public string? ClientSecret { get; private init; }

    /// <summary>
    /// Gets the verified client, or <see langword="null"/> when authentication failed or was not attempted.
    /// </summary>
    public Client? Client { get; private init; }

    /// <summary>
    /// Gets the OAuth error code (<c>invalid_client</c> or <c>invalid_request</c>) when authentication failed; otherwise <see langword="null"/>.
    /// </summary>
    public string? ErrorCode { get; private init; }

    /// <summary>
    /// Gets a human-readable description of the failure, or <see langword="null"/> when there is none. Contains no credential values.
    /// </summary>
    public string? ErrorDescription { get; private init; }

    /// <summary>
    /// Gets the result for a request that carried no client credentials.
    /// </summary>
    public static ClientAuthenticationResult NotPresented { get; } = new();

    /// <summary>
    /// Creates a successful result.
    /// </summary>
    /// <param name="clientId">The verified client id.</param>
    /// <param name="clientSecret">The secret presented, or <see langword="null"/> for public clients.</param>
    /// <param name="client">The verified client.</param>
    /// <returns>An authenticated result.</returns>
    public static ClientAuthenticationResult Authenticated(string clientId, string? clientSecret, Client client) =>
        new() { ClientId = clientId, ClientSecret = clientSecret, Client = client };

    /// <summary>
    /// Creates a failure result.
    /// </summary>
    /// <param name="errorCode">The OAuth error code.</param>
    /// <param name="errorDescription">A description that does not echo credential values.</param>
    /// <returns>A failed result.</returns>
    public static ClientAuthenticationResult Failed(string errorCode, string errorDescription) =>
        new() { ErrorCode = errorCode, ErrorDescription = errorDescription };
}
