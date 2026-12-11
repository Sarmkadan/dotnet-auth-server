#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Controllers;

using DotnetAuthServer.Configuration;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Exceptions;
using DotnetAuthServer.Handlers;
using DotnetAuthServer.Services;
using Microsoft.AspNetCore.Mvc;

/// <summary>
/// Lets a signed-in user approve or deny the device flow whose user code they read from the device
/// (RFC 8628 section 3.3). Requires a user access token presented as a Bearer credential.
/// </summary>
[ApiController]
[Route("oauth/device")]
public sealed class DeviceVerificationController : ControllerBase
{
    private readonly DeviceFlowHandler _deviceFlowHandler;
    private readonly ITokenValidator _tokenValidator;
    private readonly IUserRepository _userRepository;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeviceVerificationController"/> class.
    /// </summary>
    public DeviceVerificationController(
        DeviceFlowHandler deviceFlowHandler,
        ITokenValidator tokenValidator,
        IUserRepository userRepository)
    {
        _deviceFlowHandler = deviceFlowHandler ?? throw new ArgumentNullException(nameof(deviceFlowHandler));
        _tokenValidator = tokenValidator ?? throw new ArgumentNullException(nameof(tokenValidator));
        _userRepository = userRepository ?? throw new ArgumentNullException(nameof(userRepository));
    }

    /// <summary>
    /// Approves the pending device flow identified by <c>user_code</c> on behalf of the signed-in user.
    /// </summary>
    /// <param name="user_code">The user code shown on the device.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>200 with <c>status = approved</c> when the flow was pending and is now approved.</returns>
    /// <exception cref="AuthServerException">Thrown with <c>invalid_request</c> when the code is missing, unknown, expired or no longer pending.</exception>
    [HttpPost("approve")]
    [Consumes("application/x-www-form-urlencoded")]
    [Produces("application/json")]
    public async Task<IActionResult> ApproveDeviceFlow([FromForm] string? user_code, CancellationToken cancellationToken)
    {
        var userId = await AuthenticateUserAsync(cancellationToken);
        if (userId is null)
            return UnauthenticatedResponse();

        if (string.IsNullOrWhiteSpace(user_code))
            throw new AuthServerException(Constants.ErrorCodes.InvalidRequest, "user_code is required", 400);

        var approved = await _deviceFlowHandler.ApproveDeviceFlowAsync(user_code, userId, cancellationToken);
        if (!approved)
            throw new AuthServerException(Constants.ErrorCodes.InvalidRequest, "The user code is invalid, expired or no longer pending", 400);

        return Ok(new { status = "approved" });
    }

    /// <summary>
    /// Denies the device flow identified by <c>user_code</c>. The device receives <c>access_denied</c> on its next poll.
    /// </summary>
    /// <param name="user_code">The user code shown on the device.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>200 with <c>status = denied</c> when a matching flow was found.</returns>
    /// <exception cref="AuthServerException">Thrown with <c>invalid_request</c> when the code is missing or unknown.</exception>
    [HttpPost("deny")]
    [Consumes("application/x-www-form-urlencoded")]
    [Produces("application/json")]
    public async Task<IActionResult> DenyDeviceFlow([FromForm] string? user_code, CancellationToken cancellationToken)
    {
        var userId = await AuthenticateUserAsync(cancellationToken);
        if (userId is null)
            return UnauthenticatedResponse();

        if (string.IsNullOrWhiteSpace(user_code))
            throw new AuthServerException(Constants.ErrorCodes.InvalidRequest, "user_code is required", 400);

        var denied = await _deviceFlowHandler.DenyDeviceFlowAsync(user_code, cancellationToken);
        if (!denied)
            throw new AuthServerException(Constants.ErrorCodes.InvalidRequest, "The user code is invalid or expired", 400);

        return Ok(new { status = "denied" });
    }

    /// <summary>
    /// Resolves the Bearer access token to an active, unlocked user. Client credentials tokens and
    /// tokens whose subject is not a known user are rejected.
    /// </summary>
    /// <returns>The user identifier, or <c>null</c> when no valid user token was presented.</returns>
    private async Task<string?> AuthenticateUserAsync(CancellationToken cancellationToken)
    {
        var authorization = Request.Headers.Authorization.ToString();
        const string bearerPrefix = "Bearer ";
        if (!authorization.StartsWith(bearerPrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var token = authorization[bearerPrefix.Length..].Trim();
        if (token.Length == 0)
            return null;

        var introspection = await _tokenValidator.ValidateTokenAsync(token);
        if (!introspection.Active || string.IsNullOrEmpty(introspection.Sub))
            return null;

        var user = await _userRepository.GetByIdAsync(introspection.Sub, cancellationToken);
        return user is { IsActive: true } && !user.IsLocked() ? user.UserId : null;
    }

    private IActionResult UnauthenticatedResponse()
    {
        Response.Headers.WWWAuthenticate = $"Bearer error=\"{Constants.ErrorCodes.InvalidToken}\"";
        return Unauthorized(new
        {
            error = Constants.ErrorCodes.InvalidToken,
            error_description = "A valid user access token is required"
        });
    }
}
