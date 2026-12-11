#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Controllers;

using Microsoft.AspNetCore.Mvc;
using DotnetAuthServer.Configuration;
using DotnetAuthServer.Domain.Models;
using DotnetAuthServer.Exceptions;
using DotnetAuthServer.Handlers;
using DotnetAuthServer.Security;
using DotnetAuthServer.Services;

/// <summary>
/// OAuth2 Token endpoint for issuing access tokens
/// </summary>
[ApiController]
[Route("oauth/token")]
public sealed class TokenController : ControllerBase
{
    private readonly ITokenIssuer _tokenIssuer;
    private readonly TokenIntrospectionHandler _introspectionHandler;
    private readonly TokenRevocationHandler _revocationHandler;
    private readonly ClientAuthenticator _clientAuthenticator;
    private readonly ILogger<TokenController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="TokenController"/> class.
    /// </summary>
    public TokenController(
        ITokenIssuer tokenIssuer,
        TokenIntrospectionHandler introspectionHandler,
        TokenRevocationHandler revocationHandler,
        ClientAuthenticator clientAuthenticator,
        ILogger<TokenController> logger)
    {
        _tokenIssuer = tokenIssuer;
        _introspectionHandler = introspectionHandler;
        _revocationHandler = revocationHandler;
        _clientAuthenticator = clientAuthenticator;
        _logger = logger;
    }

    /// <summary>
    /// Handles OAuth2 token requests
    /// </summary>
    [HttpPost]
    [Consumes("application/x-www-form-urlencoded")]
    [Produces("application/json")]
    public async Task<IActionResult> RequestToken(
        [FromForm] string? grant_type,
        [FromForm] string? client_id,
        [FromForm] string? client_secret,
        [FromForm] string? code,
        [FromForm] string? redirect_uri,
        [FromForm] string? refresh_token,
        [FromForm] string? username,
        [FromForm] string? password,
        [FromForm] string? scope,
        [FromForm] string? code_verifier,
        [FromForm] string? device_code,
        CancellationToken cancellationToken)
    {
        try
        {
            // Credentials are optional here: grants that need them are checked by TokenIssuer.
            var authentication = await _clientAuthenticator.AuthenticateAsync(
                HttpContext.Request, client_id, client_secret, requireCredentials: false, cancellationToken);
            if (authentication.ErrorCode is not null)
                return ClientAuthenticationFailure(authentication);

            var tokenRequest = new TokenRequest
            {
                GrantType = grant_type,
                ClientId = authentication.ClientId ?? client_id,
                ClientSecret = authentication.ClientSecret ?? client_secret,
                Code = code,
                RedirectUri = redirect_uri,
                RefreshToken = refresh_token,
                Username = username,
                Password = password,
                Scope = scope,
                CodeVerifier = code_verifier,
                DeviceCode = device_code,
                IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString()
            };

            var response = await _tokenIssuer.HandleTokenRequestAsync(tokenRequest, cancellationToken);
            return Ok(response);
        }
        catch (AuthServerException)
        {
            // Typed OAuth errors (invalid_grant, invalid_client, ...) carry their own status and
            // are rendered as {"error","error_description"} by ErrorHandlingMiddleware.
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error in token endpoint");
            // AuthServerException will be handled by ErrorHandlingMiddleware
            // For other exceptions, return a generic server error
            var errorResponse = new
            {
                error = Constants.ErrorCodes.ServerError,
                error_description = "An unexpected error occurred"
            };
            return StatusCode(500, errorResponse);
        }
    }

    /// <summary>
    /// Introspects a token to get its claims and validity (RFC 7662).
    /// Invalid, expired, or revoked tokens are reported as inactive.
    /// </summary>
    [HttpPost("introspect")]
    [HttpPost("/oauth/introspect")]
    [Consumes("application/x-www-form-urlencoded")]
    [Produces("application/json")]
    public async Task<IActionResult> IntrospectToken(
        [FromForm] string? token,
        [FromForm] string? token_type_hint,
        [FromForm] string? client_id,
        [FromForm] string? client_secret,
        CancellationToken cancellationToken)
    {
        try
        {
            var authentication = await _clientAuthenticator.AuthenticateAsync(
                HttpContext.Request, client_id, client_secret, requireCredentials: true, cancellationToken);
            if (authentication.ErrorCode is not null)
                return ClientAuthenticationFailure(authentication);

            if (string.IsNullOrWhiteSpace(token))
            {
                return BadRequest(new
                {
                    error = Constants.ErrorCodes.InvalidRequest,
                    error_description = "token parameter is required"
                });
            }

            var result = _introspectionHandler.IntrospectToken(token);

            if (!result.Active)
                return Ok(new { active = false });

            return Ok(new
            {
                active = true,
                scope = result.Scope,
                client_id = result.ClientId,
                username = result.Username,
                token_type = result.TokenType,
                exp = result.Exp,
                iat = result.Iat,
                sub = result.Sub
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error introspecting token");
            return StatusCode(500, new
            {
                error = Constants.ErrorCodes.ServerError,
                error_description = "An unexpected error occurred"
            });
        }
    }

    /// <summary>
    /// Revokes a token (access token or refresh token) per RFC 7009.
    /// Always returns 200 OK for valid requests, even when the token is unknown,
    /// to prevent token enumeration.
    /// </summary>
    [HttpPost("revoke")]
    [HttpPost("/oauth/revoke")]
    [Consumes("application/x-www-form-urlencoded")]
    public async Task<IActionResult> RevokeToken(
        [FromForm] string? token,
        [FromForm] string? token_type_hint,
        [FromForm] string? client_id,
        [FromForm] string? client_secret,
        CancellationToken cancellationToken)
    {
        try
        {
            var authentication = await _clientAuthenticator.AuthenticateAsync(
                HttpContext.Request, client_id, client_secret, requireCredentials: true, cancellationToken);
            if (authentication.ErrorCode is not null)
                return ClientAuthenticationFailure(authentication);

            if (string.IsNullOrWhiteSpace(token))
            {
                return BadRequest(new
                {
                    error = Constants.ErrorCodes.InvalidRequest,
                    error_description = "token parameter is required"
                });
            }

            await _revocationHandler.RevokeTokenAsync(
                token, token_type_hint, cancellationToken, authentication.ClientId);
            return Ok();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error revoking token");
            return StatusCode(500, new
            {
                error = Constants.ErrorCodes.ServerError,
                error_description = "An unexpected error occurred"
            });
        }
    }

    /// <summary>
    /// Renders a failed client authentication as an RFC 6749 section 5.2 error. <c>invalid_client</c> is answered
    /// with 401 and a <c>WWW-Authenticate: Basic</c> challenge; <c>invalid_request</c> with 400.
    /// </summary>
    private IActionResult ClientAuthenticationFailure(ClientAuthenticationResult authentication)
    {
        if (string.Equals(authentication.ErrorCode, Constants.ErrorCodes.InvalidClient, StringComparison.Ordinal))
        {
            Response.Headers.WWWAuthenticate = "Basic";
            return StatusCode(401, new
            {
                error = authentication.ErrorCode,
                error_description = authentication.ErrorDescription
            });
        }

        return BadRequest(new
        {
            error = authentication.ErrorCode,
            error_description = authentication.ErrorDescription
        });
    }
}
