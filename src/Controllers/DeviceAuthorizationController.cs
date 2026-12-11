#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Controllers;

using DotnetAuthServer.Configuration;
using DotnetAuthServer.Exceptions;
using DotnetAuthServer.Handlers;
using DotnetAuthServer.Security;
using Microsoft.AspNetCore.Mvc;

/// <summary>
/// OAuth2 Device Authorization endpoint (RFC 8628 section 3.1). A device that cannot show a browser posts
/// here to receive a device code to poll with and a short user code for the user to enter.
/// </summary>
[ApiController]
[Route("oauth/device_authorization")]
public sealed class DeviceAuthorizationController : ControllerBase
{
    private readonly ClientAuthenticator _clientAuthenticator;
    private readonly DeviceFlowHandler _deviceFlowHandler;
    private readonly AuthServerOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeviceAuthorizationController"/> class.
    /// </summary>
    public DeviceAuthorizationController(
        ClientAuthenticator clientAuthenticator,
        DeviceFlowHandler deviceFlowHandler,
        AuthServerOptions options)
    {
        _clientAuthenticator = clientAuthenticator ?? throw new ArgumentNullException(nameof(clientAuthenticator));
        _deviceFlowHandler = deviceFlowHandler ?? throw new ArgumentNullException(nameof(deviceFlowHandler));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>
    /// Starts a device authorization request for an authenticated client.
    /// </summary>
    [HttpPost]
    [Consumes("application/x-www-form-urlencoded")]
    [Produces("application/json")]
    public async Task<IActionResult> RequestDeviceAuthorization(
        [FromForm] string? client_id,
        [FromForm] string? client_secret,
        [FromForm] string? scope,
        CancellationToken cancellationToken)
    {
        var authentication = await _clientAuthenticator.AuthenticateAsync(
            HttpContext.Request, client_id, client_secret, requireCredentials: true, cancellationToken);
        if (authentication.ErrorCode is not null)
        {
            var status = authentication.ErrorCode == Constants.ErrorCodes.InvalidClient ? 401 : 400;
            throw new AuthServerException(authentication.ErrorCode, authentication.ErrorDescription ?? "Client authentication failed", status);
        }

        var client = authentication.Client ?? throw new InvalidClientException("Client authentication is required");
        if (!client.IsGrantTypeAllowed(Constants.GrantTypes.DeviceCode))
            throw new UnauthorizedClientException("The client is not allowed to use the device code grant");

        var initiation = await _deviceFlowHandler.InitiateFlowAsync(client.ClientId, scope, cancellationToken);

        return Ok(new
        {
            device_code = initiation.DeviceCode,
            user_code = initiation.UserCode,
            verification_uri = $"{_options.IssuerUrl}/oauth/device",
            expires_in = initiation.ExpiresIn,
            interval = initiation.Interval
        });
    }
}
