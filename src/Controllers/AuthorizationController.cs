#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Controllers;

using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using DotnetAuthServer.Configuration;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Domain.Models;
using DotnetAuthServer.Exceptions;
using DotnetAuthServer.Services;

/// <summary>
/// OAuth2 Authorization endpoint for handling authorization requests
/// </summary>
[ApiController]
[Route("oauth/authorize")]
public sealed class AuthorizationController : ControllerBase
{
    private readonly AuthorizationService _authorizationService;
    private readonly ConsentService _consentService;
    private readonly IUserRepository _userRepository;
    private readonly IClientRepository _clientRepository;
    private readonly ILogger<AuthorizationController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AuthorizationController"/> class.
    /// </summary>
    public AuthorizationController(
        AuthorizationService authorizationService,
        ConsentService consentService,
        IUserRepository userRepository,
        IClientRepository clientRepository,
        ILogger<AuthorizationController> logger)
    {
        _authorizationService = authorizationService;
        _consentService = consentService;
        _userRepository = userRepository;
        _clientRepository = clientRepository;
        _logger = logger;
    }

    /// <summary>
    /// Handles authorization requests (GET)
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> AuthorizeAsync(
        [FromQuery] string? client_id,
        [FromQuery] string? response_type,
        [FromQuery] string? redirect_uri,
        [FromQuery] string? scope,
        [FromQuery] string? state,
        [FromQuery] string? nonce,
        [FromQuery] string? code_challenge,
        [FromQuery] string? code_challenge_method,
        [FromQuery] string? display,
        [FromQuery] string? prompt,
        [FromQuery] int? max_age,
        [FromQuery] string? login_hint,
        CancellationToken cancellationToken)
    {
        try
        {
            var authRequest = new AuthorizationRequest
            {
                ClientId = client_id,
                ResponseType = response_type,
                RedirectUri = redirect_uri,
                Scope = scope,
                State = state,
                Nonce = nonce,
                CodeChallenge = code_challenge,
                CodeChallengeMethod = code_challenge_method,
                Display = display,
                Prompt = prompt,
                MaxAge = max_age,
                LoginHint = login_hint
            };

            // Validate the authorization request
            var validatedRequest = await _authorizationService.ValidateAuthorizationRequestAsync(
                authRequest, cancellationToken);

            // In a real implementation, this would redirect to login and consent screens
            // For now, return the validated request details
            return Ok(new
            {
                message = "Authorization request validated",
                clientId = validatedRequest.ClientId,
                redirectUri = validatedRequest.RedirectUri,
                requestedScopes = validatedRequest.GetRequestedScopes().ToList(),
                requiresPkce = validatedRequest.HasPkce()
            });
        }
        catch (AuthServerException ex)
        {
            _logger.LogWarning("Authorization request error: {ErrorCode} - {Message}",
                ex.ErrorCode, ex.Message);

            // Redirect errors only to a redirect_uri registered for a resolved client (RFC 6749 4.1.2.1);
            // otherwise the error is returned directly so the user is never sent to an unregistered URI.
            if (await IsRegisteredRedirectUriAsync(client_id, redirect_uri, cancellationToken))
            {
                var errorParameters = new Dictionary<string, string?>
                {
                    ["error"] = ex.ErrorCode,
                    ["error_description"] = ex.ErrorDescription ?? ex.Message
                };

                if (!string.IsNullOrEmpty(state))
                    errorParameters["state"] = state;

                return Redirect(QueryHelpers.AddQueryString(redirect_uri!, errorParameters));
            }

            return StatusCode(ex.StatusCode, ex.ToErrorResponse());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error in authorization endpoint");
            var errorResponse = new
            {
                error = Constants.ErrorCodes.ServerError,
                error_description = "An unexpected error occurred"
            };
            return StatusCode(500, errorResponse);
        }
    }

    /// <summary>
    /// Returns true when <paramref name="clientId"/> resolves to an active client that has <paramref name="redirectUri"/> registered.
    /// </summary>
    private async Task<bool> IsRegisteredRedirectUriAsync(string? clientId, string? redirectUri, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(redirectUri))
            return false;

        var client = await _clientRepository.GetActiveClientAsync(clientId, cancellationToken);
        return client is not null && client.IsRedirectUriValid(redirectUri);
    }

    /// <summary>
    /// Gets the consent prompt for user approval
    /// </summary>
    [HttpGet("consent")]
    public async Task<IActionResult> GetConsentPromptAsync(
        [FromQuery] string? client_id,
        [FromQuery] string? user_id,
        [FromQuery] string? scope,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(client_id) || string.IsNullOrWhiteSpace(user_id))
            {
                return BadRequest(new
                {
                    error = Constants.ErrorCodes.InvalidRequest,
                    error_description = "client_id and user_id are required"
                });
            }

            var user = await _userRepository.GetByIdAsync(user_id, cancellationToken);
            if (user is null)
            {
                return NotFound(new
                {
                    error = Constants.ErrorCodes.InvalidRequest,
                    error_description = "User not found"
                });
            }

            var authRequest = new AuthorizationRequest
            {
                ClientId = client_id,
                Scope = scope
            };

            var consentResponse = await _authorizationService.GetConsentPromptAsync(
                authRequest, user, cancellationToken);

            return Ok(consentResponse);
        }
        catch (AuthServerException ex)
        {
            _logger.LogWarning("Consent prompt error: {ErrorCode} - {Message}", ex.ErrorCode, ex.Message);
            return StatusCode(ex.StatusCode, ex.ToErrorResponse());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting consent prompt");
            return StatusCode(500, new
            {
                error = Constants.ErrorCodes.ServerError,
                error_description = "An unexpected error occurred"
            });
        }
    }

    /// <summary>
    /// Handles consent form submission (POST)
    /// </summary>
    [HttpPost("consent")]
    [Consumes("application/x-www-form-urlencoded")]
    public async Task<IActionResult> SubmitConsentAsync(
        [FromForm] string? client_id,
        [FromForm] string? user_id,
        [FromForm] bool approved,
        [FromForm] string? granted_scopes,
        [FromForm] string? state,
        CancellationToken cancellationToken,
        [FromForm] bool remember_consent = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(client_id) || string.IsNullOrWhiteSpace(user_id))
            {
                return BadRequest(new
                {
                    error = Constants.ErrorCodes.InvalidRequest,
                    error_description = "client_id and user_id are required"
                });
            }

            var consentRequest = new ConsentRequest
            {
                ClientId = client_id,
                UserId = user_id,
                Approved = approved,
                GrantedScopes = (granted_scopes ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList(),
                RememberConsent = remember_consent,
                IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
                UserAgent = Request.Headers.UserAgent.ToString()
            };

            var consent = await _consentService.RecordConsentAsync(consentRequest, cancellationToken);

            return Ok(new
            {
                message = "Consent submitted",
                consentId = consent.ConsentId,
                clientId = client_id,
                approved = approved,
                grantedScopes = consent.GetGrantedScopes(),
                expiresAt = consent.ExpiresAt,
                state = state
            });
        }
        catch (AuthServerException ex)
        {
            _logger.LogWarning("Consent submission error: {ErrorCode} - {Message}", ex.ErrorCode, ex.Message);
            return StatusCode(ex.StatusCode, ex.ToErrorResponse());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error submitting consent");
            return StatusCode(500, new
            {
                error = Constants.ErrorCodes.ServerError,
                error_description = "An unexpected error occurred"
            });
        }
    }
}
