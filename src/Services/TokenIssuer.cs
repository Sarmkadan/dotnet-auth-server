#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// ====================================================================

namespace DotnetAuthServer.Services;

using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using DotnetAuthServer.Configuration;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Diagnostics;
using DotnetAuthServer.Domain.Entities;
using DotnetAuthServer.Domain.Models;
using DotnetAuthServer.Exceptions;
using DotnetAuthServer.Extensions;
using DotnetAuthServer.Handlers;
using DotnetAuthServer.Security;

/// <summary>
/// Service for issuing and managing OAuth2/OIDC tokens
/// </summary>
public sealed class TokenIssuer : ITokenIssuer
{
    // Bcrypt hash of a random secret nobody knows. Checked against when the username is unknown,
    // so both branches of the password grant do the same bcrypt work. Cost matches UserService.
    private static readonly string DummyPasswordHash =
        BCrypt.Net.BCrypt.HashPassword(Guid.NewGuid().ToString("N"), workFactor: 12);

    private readonly AuthServerOptions _options;
    private readonly IUserRepository _userRepository;
    private readonly IClientRepository _clientRepository;
    private readonly IAuthorizationGrantRepository _grantRepository;
    private readonly IRefreshTokenRepository _refreshTokenRepository;
    private readonly ILoginRateLimiter _loginRateLimiter;
    private readonly DeviceFlowHandler _deviceFlowHandler;
    private readonly ILogger<TokenIssuer> _logger;

    /// <summary>
    /// Initializes a new token issuer.
    /// </summary>
    public TokenIssuer(
        AuthServerOptions options,
        IUserRepository userRepository,
        IClientRepository clientRepository,
        IAuthorizationGrantRepository grantRepository,
        IRefreshTokenRepository refreshTokenRepository,
        ILoginRateLimiter loginRateLimiter,
        ILogger<TokenIssuer> logger,
        DeviceFlowHandler deviceFlowHandler)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _userRepository = userRepository ?? throw new ArgumentNullException(nameof(userRepository));
        _clientRepository = clientRepository ?? throw new ArgumentNullException(nameof(clientRepository));
        _grantRepository = grantRepository ?? throw new ArgumentNullException(nameof(grantRepository));
        _refreshTokenRepository = refreshTokenRepository ?? throw new ArgumentNullException(nameof(refreshTokenRepository));
        _loginRateLimiter = loginRateLimiter ?? throw new ArgumentNullException(nameof(loginRateLimiter));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _deviceFlowHandler = deviceFlowHandler ?? throw new ArgumentNullException(nameof(deviceFlowHandler));
    }

    /// <summary>
    /// Handles token request and returns a token response
    /// </summary>
    public async Task<TokenResponse> HandleTokenRequestAsync(
        TokenRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
            throw new ArgumentNullException(nameof(request));

        using var activity = AuthServerTelemetry.ActivitySource.StartActivity("oauth.token");
        activity?.SetTag("oauth.grant_type", AuthServerTelemetry.NormalizeGrantType(request.GrantType));

        try
        {
            if (!request.IsValid())
                throw new AuthServerException(
                    Constants.ErrorCodes.InvalidRequest,
                    "The request is missing required parameters",
                    400);

            if (string.IsNullOrWhiteSpace(request.GrantType))
                throw new AuthServerException(
                    Constants.ErrorCodes.InvalidRequest,
                    "grant_type is required",
                    400);

            var response = request.GrantType switch
            {
                Constants.GrantTypes.AuthorizationCode =>
                    await HandleAuthorizationCodeGrantAsync(request, cancellationToken),
                Constants.GrantTypes.RefreshToken =>
                    await HandleRefreshTokenGrantAsync(request, cancellationToken),
                Constants.GrantTypes.ClientCredentials =>
                    await HandleClientCredentialsGrantAsync(request, cancellationToken),
                Constants.GrantTypes.Password =>
                    await HandlePasswordGrantAsync(request, cancellationToken),
                Constants.GrantTypes.DeviceCode =>
                    await HandleDeviceCodeGrantAsync(request, cancellationToken),
                _ => throw new AuthServerException(
                    Constants.ErrorCodes.UnsupportedGrantType,
                    $"Grant type '{request.GrantType}' is not supported",
                    400)
            };

            AuthServerTelemetry.TokensIssued.Add(1, new KeyValuePair<string, object?>("grant_type", request.GrantType));
            return response;
        }
        catch (AuthServerException ex)
        {
            RecordGrantFailure(activity, ex.ErrorCode);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error handling token request for grant type: {GrantType}", request?.GrantType);
            RecordGrantFailure(activity, Constants.ErrorCodes.ServerError);
            throw new AuthServerException(
                Constants.ErrorCodes.ServerError,
                "Token issuance failed due to server error",
                500,
                null,
                null,
                ex);
        }
    }

    private static void RecordGrantFailure(Activity? activity, string errorCode)
    {
        AuthServerTelemetry.GrantsFailed.Add(1, new KeyValuePair<string, object?>("error_code", errorCode));
        activity?.SetStatus(ActivityStatusCode.Error, errorCode);
    }

    /// <summary>
    /// Handles authorization code grant (standard OAuth2 code flow)
    /// </summary>
    private async Task<TokenResponse> HandleAuthorizationCodeGrantAsync(
        TokenRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
            throw new ArgumentNullException(nameof(request));

        try
        {
            if (!request.IsValidForGrantType(Constants.GrantTypes.AuthorizationCode))
                throw new InvalidGrantException("Authorization code or redirect_uri is missing");

            // IsValidForGrantType() guarantees the code is present; IsValid() guarantees the client_id is present
            ArgumentNullException.ThrowIfNull(request.Code);
            ArgumentNullException.ThrowIfNull(request.ClientId);
            var grant = await _grantRepository.GetByCodeAsync(request.Code, cancellationToken);
            if (grant is null || !grant.IsValid())
                throw new InvalidGrantException("Authorization code is invalid or expired");

            var client = await _clientRepository.GetActiveClientAsync(request.ClientId, cancellationToken);
            if (client is null)
                throw new InvalidClientException("Client not found or inactive");

            if (client.IsConfidential && string.IsNullOrWhiteSpace(request.ClientSecret))
                throw new InvalidClientException("Client secret is required");

            if (client.IsConfidential && !ValidateClientSecret(client, request.ClientSecret))
                throw new InvalidClientException("Invalid client secret");

            // RFC 6749 4.1.3: a code may only be redeemed by the client it was issued to
            if (!grant.ClientId.Equals(request.ClientId, StringComparison.Ordinal))
                throw new InvalidGrantException("Authorization code was issued to another client");

            // RFC 6749 4.1.3: redirect_uri must be identical to the one used in the authorization request
            if (!grant.RedirectUri.Equals(request.RedirectUri, StringComparison.Ordinal))
                throw new InvalidGrantException("Redirect URI does not match");

            // Validate PKCE if required
            if (!string.IsNullOrWhiteSpace(grant.CodeChallenge))
            {
                if (!grant.ValidatePkceCodeVerifier(request.CodeVerifier))
                    throw new AuthServerException(
                        Constants.ErrorCodes.InvalidRequest,
                        "PKCE code verifier is invalid",
                        400);
            }

            // The IsValid() check above is not enough on its own: a concurrent request can pass it too.
            // Only one caller may flip the grant to used; the others are rejected here.
            if (!await _grantRepository.TryMarkAsUsedAsync(grant.GrantId, cancellationToken))
                throw new InvalidGrantException("Authorization code is invalid or expired");

            var user = await _userRepository.GetByIdAsync(grant.UserId, cancellationToken);
            if (user is null)
                throw new AuthServerException(
                    Constants.ErrorCodes.ServerError,
                    "User not found",
                    500);

            var scopes = grant.GrantedScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var accessToken = GenerateAccessToken(user, request.ClientId, scopes, GetAccessTokenLifetime(client));
            var refreshToken = await GenerateAndStoreRefreshTokenAsync(
                user.UserId,
                request.ClientId,
                grant.GrantedScopes,
                GetRefreshTokenLifetime(client),
                cancellationToken);

            _logger.LogInformation(
                "Authorization code grant successful: user={UserId}, client={ClientId}, scopes={Scopes}",
                user.UserId,
                request.ClientId,
                grant.GrantedScopes);

            return new TokenResponse
            {
                AccessToken = accessToken,
                TokenType = Constants.TokenTypes.Bearer,
                ExpiresIn = GetAccessTokenLifetime(client),
                RefreshToken = refreshToken,
                Scope = grant.GrantedScopes
            };
        }
        catch (AuthServerException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error handling authorization code grant");
            throw new AuthServerException(
                Constants.ErrorCodes.ServerError,
                "Authorization code grant failed",
                500,
                null,
                null,
                ex);
        }
    }

    /// <summary>
    /// Handles refresh token grant with proper token rotation.
    /// The old token is revoked *before* the new token is created so that
    /// a concurrent replay of the same token is rejected rather than silently
    /// succeeding. Clock-skew tolerance is applied when evaluating expiry so
    /// that clients whose clocks lag the server by up to
    /// <see cref="AuthServerOptions.ClockSkewToleranceSeconds"/> are still served.
    /// </summary>
    private async Task<TokenResponse> HandleRefreshTokenGrantAsync(
        TokenRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
            throw new ArgumentNullException(nameof(request));

        if (string.IsNullOrWhiteSpace(request.RefreshToken))
            throw new AuthServerException(
                Constants.ErrorCodes.InvalidRequest,
                "refresh_token is required",
                400);

        try
        {
            var tokenHash = HashToken(request.RefreshToken!);
            var token = await _refreshTokenRepository.GetByTokenHashAsync(tokenHash, cancellationToken);

            if (token is null)
                throw new InvalidGrantException("Refresh token is invalid or expired");

            // RFC 6749 6: the refresh token is bound to the client it was issued to. Authenticate that
            // client before touching the token, so a stolen token presented by another client is rejected
            // without rotating or revoking anything.
            var client = await _clientRepository.GetActiveClientAsync(request.ClientId!, cancellationToken);
            if (client is null)
                throw new InvalidClientException("Client not found or inactive");

            if (client.IsConfidential && string.IsNullOrWhiteSpace(request.ClientSecret))
                throw new InvalidClientException("Client secret is required");

            if (client.IsConfidential && !ValidateClientSecret(client, request.ClientSecret))
                throw new InvalidClientException("Invalid client secret");

            if (!token.ClientId.Equals(request.ClientId, StringComparison.Ordinal))
                throw new InvalidGrantException("Refresh token was issued to another client");

            if (token.IsRevoked)
            {
                LogRevokedRefreshTokenPresented(token);

                // Reuse of a rotated token means it was copied before rotation: revoke the whole
                // family so the attacker's copy and the legitimate client's newest token both die.
                if (token.RevocationReason == RefreshToken.RotationRevocationReason)
                {
                    await RevokeFamilyAsync(token, cancellationToken);
                    throw new InvalidGrantException(
                        "Refresh token has been revoked. All tokens for this grant have been invalidated.");
                }

                throw new InvalidGrantException("Refresh token is invalid or expired");
            }

            // Apply clock-skew tolerance: accept tokens that expired within the
            // tolerance window so clients with slightly-behind clocks are not
            // rejected. Tokens that expired well beyond the window are refused.
            var tolerance = TimeSpan.FromSeconds(_options.ClockSkewToleranceSeconds);
            if (DateTime.UtcNow > token.ExpiresAt.Add(tolerance))
                throw new InvalidGrantException("Refresh token has expired.");

            // Revoke the old token *before* issuing a new one. The compare-and-revoke is the rotation
            // lock: of several concurrent requests presenting this token, only one can revoke it. A loser
            // saw the token as valid but lost the race, which is the same as presenting it after rotation.
            if (!await _refreshTokenRepository.TryRevokeAsync(
                    token.TokenId, RefreshToken.RotationRevocationReason, cancellationToken))
            {
                await RevokeFamilyAsync(token, cancellationToken);
                throw new InvalidGrantException(
                    "Refresh token has been revoked. All tokens for this grant have been invalidated.");
            }

            var user = await _userRepository.GetByIdAsync(token.UserId, cancellationToken);
            if (user is null)
                throw new AuthServerException(
                    Constants.ErrorCodes.ServerError,
                    "User not found",
                    500);

            var scopes = token.GrantedScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var accessToken = GenerateAccessToken(user, token.ClientId, scopes, GetAccessTokenLifetime(client));
            var newRefreshToken = request.RefreshToken;

            if (_options.AutoRefreshTokenRotation)
            {
                newRefreshToken = GenerateTokenValue();
                var newTokenHash = HashToken(newRefreshToken);
                var newToken = token.CreateRotatedToken(
                    Guid.NewGuid().ToString(),
                    newTokenHash,
                    DateTime.UtcNow.AddSeconds(GetRefreshTokenLifetime(client)));
                await _refreshTokenRepository.CreateAsync(newToken, cancellationToken);
            }

            _logger.LogInformation(
                "Refresh token grant successful: user={UserId}, client={ClientId}",
                user.UserId,
                token.ClientId);

            return new TokenResponse
            {
                AccessToken = accessToken,
                TokenType = Constants.TokenTypes.Bearer,
                ExpiresIn = GetAccessTokenLifetime(client),
                RefreshToken = newRefreshToken,
                Scope = token.GrantedScopes
            };
        }
        catch (AuthServerException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error handling refresh token grant");
            throw new AuthServerException(
                Constants.ErrorCodes.ServerError,
                "Refresh token grant failed",
                500,
                null,
                null,
                ex);
        }
    }

    /// <summary>
    /// Revokes every live refresh token that belongs to the same rotation family as <paramref name="reused"/>.
    /// Family membership is scoped by <see cref="RefreshToken.FamilyId"/>, so other authorizations of the same
    /// user and client are left untouched.
    /// </summary>
    private async Task RevokeFamilyAsync(RefreshToken reused, CancellationToken cancellationToken)
    {
        var userTokens = await _refreshTokenRepository.GetByUserIdAsync(reused.UserId, cancellationToken);
        var family = userTokens
            .Where(t => t.FamilyId == reused.FamilyId && !t.IsRevoked)
            .ToList();

        foreach (var member in family)
        {
            member.Revoke(RefreshToken.ReuseRevocationReason);
            await _refreshTokenRepository.UpdateAsync(member, cancellationToken);
        }

        _logger.LogWarning(
            "Revoked {Count} refresh tokens in family {FamilyId} after reuse of token {TokenId}",
            family.Count, reused.FamilyId, reused.TokenId);
    }

    /// <summary>
    /// Logs a presented refresh token that is already revoked. A token revoked by rotation is reuse
    /// (possible theft); any other revocation reason is logged as a revoked token being presented.
    /// </summary>
    private void LogRevokedRefreshTokenPresented(RefreshToken token)
    {
        if (token.RevocationReason == RefreshToken.RotationRevocationReason)
        {
            SecurityEventLog.RefreshTokenReuseDetected(
                _logger, token.TokenId, token.UserId, token.ClientId, token.FamilyId);
            return;
        }

        SecurityEventLog.RevokedRefreshTokenPresented(
            _logger, token.TokenId, token.UserId, token.ClientId, token.FamilyId, token.RevocationReason ?? "unspecified");
    }

    /// <summary>
    /// Handles the device authorization grant (RFC 8628 section 3.4). Each poll maps to one of the
    /// RFC error codes until the user approves; the approving poll consumes the device code and issues tokens.
    /// </summary>
    private async Task<TokenResponse> HandleDeviceCodeGrantAsync(
        TokenRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
            throw new ArgumentNullException(nameof(request));

        if (!request.IsValidForGrantType(Constants.GrantTypes.DeviceCode))
            throw new AuthServerException(
                Constants.ErrorCodes.InvalidRequest,
                "device_code is required",
                400);

        try
        {
            ArgumentNullException.ThrowIfNull(request.ClientId);
            var client = await _clientRepository.GetActiveClientAsync(request.ClientId, cancellationToken);
            if (client is null)
                throw new InvalidClientException("Client not found or inactive");

            if (!client.IsGrantTypeAllowed(Constants.GrantTypes.DeviceCode))
                throw new UnauthorizedClientException("The client is not allowed to use the device code grant");

            if (client.IsConfidential && string.IsNullOrWhiteSpace(request.ClientSecret))
                throw new InvalidClientException("Client secret is required");

            if (client.IsConfidential && !ValidateClientSecret(client, request.ClientSecret))
                throw new InvalidClientException("Invalid client secret");

            // Polling consumes the device code on approval, so the client binding is checked inside the handler
            var poll = await _deviceFlowHandler.PollDeviceFlowAsync(request.DeviceCode!, request.ClientId, cancellationToken);

            if (string.Equals(poll.Error, Constants.ErrorCodes.SlowDown, StringComparison.Ordinal))
                throw new AuthServerException(Constants.ErrorCodes.SlowDown, "Polling too fast; increase the interval", 400);

            switch (poll.Status)
            {
                case DeviceFlowStatus.Pending:
                    throw new AuthServerException(
                        Constants.ErrorCodes.AuthorizationPending,
                        "The user has not yet approved the device",
                        400);
                case DeviceFlowStatus.Denied:
                    throw new AuthServerException(Constants.ErrorCodes.AccessDenied, "The user denied the request", 400);
                case DeviceFlowStatus.Expired:
                    throw new AuthServerException(Constants.ErrorCodes.ExpiredToken, "The device code has expired", 400);
                case DeviceFlowStatus.Approved:
                    break;
                default:
                    throw new InvalidGrantException("Device code is invalid or has already been used");
            }

            var user = poll.UserId is null ? null : await _userRepository.GetByIdAsync(poll.UserId, cancellationToken);
            if (user is null)
                throw new AuthServerException(
                    Constants.ErrorCodes.ServerError,
                    "User not found",
                    500);

            var scopes = (poll.Scope ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var accessToken = GenerateAccessToken(user, request.ClientId, scopes, GetAccessTokenLifetime(client));
            var refreshToken = await GenerateAndStoreRefreshTokenAsync(
                user.UserId,
                request.ClientId,
                poll.Scope ?? "",
                GetRefreshTokenLifetime(client),
                cancellationToken);

            // Idempotent: the poll already removed the session; this keeps the single-use contract explicit
            await _deviceFlowHandler.CompleteDeviceFlowAsync(request.DeviceCode!, cancellationToken);

            _logger.LogInformation(
                "Device code grant successful: user={UserId}, client={ClientId}, scopes={Scopes}",
                user.UserId,
                request.ClientId,
                poll.Scope);

            return new TokenResponse
            {
                AccessToken = accessToken,
                TokenType = Constants.TokenTypes.Bearer,
                ExpiresIn = GetAccessTokenLifetime(client),
                RefreshToken = refreshToken,
                Scope = poll.Scope
            };
        }
        catch (AuthServerException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error handling device code grant");
            throw new AuthServerException(
                Constants.ErrorCodes.ServerError,
                "Device code grant failed",
                500,
                null,
                null,
                ex);
        }
    }

    /// <summary>
    /// Handles client credentials grant (machine-to-machine)
    /// </summary>
    private async Task<TokenResponse> HandleClientCredentialsGrantAsync(
        TokenRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
            throw new ArgumentNullException(nameof(request));

        try
        {
            ArgumentNullException.ThrowIfNull(request.ClientId);
            var client = await _clientRepository.GetActiveClientAsync(request.ClientId, cancellationToken);
            if (client is null)
                throw new InvalidClientException("Client not found or inactive");

            if (client.IsConfidential && string.IsNullOrWhiteSpace(request.ClientSecret))
                throw new InvalidClientException("Client secret is required");

            if (client.IsConfidential && !ValidateClientSecret(client, request.ClientSecret))
                throw new InvalidClientException("Invalid client secret");

            if (!client.IsGrantTypeAllowed(Constants.GrantTypes.ClientCredentials))
                throw new UnauthorizedClientException(
                    "The client is not authorized to use the client_credentials grant type");

            // Omitted scope defaults to everything the client may request (RFC 6749 section 3.3).
            var scopes = string.IsNullOrWhiteSpace(request.Scope)
                ? client.AllowedScopes.Distinct(StringComparer.Ordinal).ToList()
                : request.Scope.ParseScopes().ToList();

            if (scopes.Any(scope => !client.IsScopeAllowed(scope)))
                throw new InvalidScopeException(
                    "The requested scope is not allowed for this client");

            var grantedScope = scopes.JoinScopes();
            var accessToken = GenerateClientCredentialsAccessToken(client, scopes);

            _logger.LogInformation(
                "Client credentials grant successful: client={ClientId}, scopes={Scopes}",
                request.ClientId,
                grantedScope);

            return new TokenResponse
            {
                AccessToken = accessToken,
                TokenType = Constants.TokenTypes.Bearer,
                ExpiresIn = GetAccessTokenLifetime(client),
                Scope = grantedScope.Length > 0 ? grantedScope : null
            };
        }
        catch (AuthServerException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error handling client credentials grant for client: {ClientId}", request?.ClientId);
            throw new AuthServerException(
                Constants.ErrorCodes.ServerError,
                "Client credentials grant failed",
                500,
                null,
                null,
                ex);
        }
    }

    /// <summary>
    /// Handles resource owner password credentials grant (legacy)
    /// </summary>
    private async Task<TokenResponse> HandlePasswordGrantAsync(
        TokenRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
            throw new ArgumentNullException(nameof(request));

        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
            throw new AuthServerException(
                Constants.ErrorCodes.InvalidRequest,
                "Username and password are required",
                400);

        try
        {
            // Enforce per-username and per-IP rate limiting before touching the database
            await _loginRateLimiter.ThrowIfBlockedAsync(request.Username, request.IpAddress, cancellationToken);

            ArgumentNullException.ThrowIfNull(request.ClientId);
            var client = await _clientRepository.GetActiveClientAsync(request.ClientId, cancellationToken);
            if (client is null)
                throw new InvalidClientException("Client not found or inactive");

            if (!client.IsGrantTypeAllowed(Constants.GrantTypes.Password))
                throw new UnauthorizedClientException("The client is not allowed to use the password grant");

            var user = await _userRepository.GetByUsernameAsync(request.Username, cancellationToken);

            // Run one bcrypt check on every path so an unknown username takes as long as a wrong password
            var storedHash = user is not null && !string.IsNullOrEmpty(user.PasswordHash)
                ? user.PasswordHash
                : DummyPasswordHash;
            var passwordMatches = PasswordVerifier.Verify(request.Password, storedHash);

            if (user is null || user.IsLocked() || !passwordMatches)
            {
                await _loginRateLimiter.RecordFailureAsync(request.Username, request.IpAddress, cancellationToken);
                throw new AuthServerException(
                    Constants.ErrorCodes.InvalidGrant,
                    "Invalid credentials",
                    400);
            }

            await _loginRateLimiter.RecordSuccessAsync(request.Username, cancellationToken);

            var scopes = (request.Scope ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var accessToken = GenerateAccessToken(user, request.ClientId, scopes, GetAccessTokenLifetime(client));
            var refreshToken = await GenerateAndStoreRefreshTokenAsync(
                user.UserId,
                request.ClientId,
                request.Scope ?? "",
                GetRefreshTokenLifetime(client),
                cancellationToken);

            _logger.LogInformation(
                "Password grant successful: user={UserId}, client={ClientId}",
                user.UserId,
                request.ClientId);

            return new TokenResponse
            {
                AccessToken = accessToken,
                TokenType = Constants.TokenTypes.Bearer,
                ExpiresIn = GetAccessTokenLifetime(client),
                RefreshToken = refreshToken,
                Scope = request.Scope
            };
        }
        catch (AuthServerException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error handling password grant for username: {Username}", request.Username);
            throw new AuthServerException(
                Constants.ErrorCodes.ServerError,
                "Password grant failed",
                500,
                null,
                null,
                ex);
        }
    }

    /// <summary>
    /// Generates a JWT access token for a user
    /// </summary>
    private string GenerateAccessToken(User user, string clientId, IEnumerable<string> scopes,
        int lifetimeSeconds)
    {
        if (user is null)
            throw new ArgumentNullException(nameof(user));

        try
        {
            var now = DateTime.UtcNow;
            var expiresAt = now.AddSeconds(lifetimeSeconds);

            var claims = new List<Claim>
            {
                new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
                new(Constants.Claims.Sub, user.UserId),
                new(Constants.Claims.Iss, _options.IssuerUrl),
                new(Constants.Claims.Aud, clientId),
                new(Constants.Claims.Iat, new DateTimeOffset(now).ToUnixTimeSeconds().ToString()),
                new(Constants.Claims.Exp, new DateTimeOffset(expiresAt).ToUnixTimeSeconds().ToString()),
                new(Constants.Claims.Scope, string.Join(" ", scopes))
            };

            // Add user claims
            if (!string.IsNullOrWhiteSpace(user.Email))
                claims.Add(new Claim(Constants.Claims.Email, user.Email));
            if (user.EmailVerified)
                claims.Add(new Claim(Constants.Claims.EmailVerified, "true"));

            foreach (var role in user.Roles)
                claims.Add(new Claim(Constants.Claims.Roles, role));

            var signingKey = SigningKeyIdentity.CreateSigningKey(_options.JwtSigningKey);
            var credentials = new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256);

            var token = new JwtSecurityToken(
                issuer: _options.IssuerUrl,
                audience: clientId,
                claims: claims,
                expires: expiresAt,
                signingCredentials: credentials);

            return new JwtSecurityTokenHandler().WriteToken(token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error generating access token for user: {UserId}", user.UserId);
            throw new AuthServerException(
                Constants.ErrorCodes.ServerError,
                "Token generation failed",
                500,
                null,
                null,
                ex);
        }
    }

    /// <summary>
    /// Generates a JWT access token for client credentials flow
    /// </summary>
    private string GenerateClientCredentialsAccessToken(Client client, IEnumerable<string> scopes)
    {
        if (client is null)
            throw new ArgumentNullException(nameof(client));

        try
        {
            var now = DateTime.UtcNow;
            var expiresAt = now.AddSeconds(GetAccessTokenLifetime(client));

            var claims = new List<Claim>
            {
                new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
                new(Constants.Claims.Sub, client.ClientId),
                new(Constants.Claims.Iss, _options.IssuerUrl),
                new(Constants.Claims.Aud, client.ClientId),
                new(Constants.Claims.Iat, new DateTimeOffset(now).ToUnixTimeSeconds().ToString()),
                new(Constants.Claims.Exp, new DateTimeOffset(expiresAt).ToUnixTimeSeconds().ToString()),
                new(Constants.Claims.Scope, string.Join(" ", scopes))
            };

            var signingKey = SigningKeyIdentity.CreateSigningKey(_options.JwtSigningKey);
            var credentials = new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256);

            var token = new JwtSecurityToken(
                issuer: _options.IssuerUrl,
                audience: client.ClientId,
                claims: claims,
                expires: expiresAt,
                signingCredentials: credentials);

            return new JwtSecurityTokenHandler().WriteToken(token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error generating client credentials access token for client: {ClientId}", client.ClientId);
            throw new AuthServerException(
                Constants.ErrorCodes.ServerError,
                "Token generation failed",
                500,
                null,
                null,
                ex);
        }
    }

    /// <summary>
    /// Generates and stores a refresh token
    /// </summary>
    private async Task<string> GenerateAndStoreRefreshTokenAsync(
        string userId,
        string clientId,
        string scopes,
        int lifetimeSeconds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("User ID cannot be null or whitespace", nameof(userId));

        if (string.IsNullOrWhiteSpace(clientId))
            throw new ArgumentException("Client ID cannot be null or whitespace", nameof(clientId));

        try
        {
            var tokenValue = GenerateTokenValue();
            var tokenHash = HashToken(tokenValue);

            var refreshToken = new RefreshToken
            {
                TokenId = Guid.NewGuid().ToString(),
                TokenHash = tokenHash,
                ClientId = clientId,
                UserId = userId,
                GrantedScopes = scopes,
                ExpiresAt = DateTime.UtcNow.AddSeconds(lifetimeSeconds)
            };

            await _refreshTokenRepository.CreateAsync(refreshToken, cancellationToken);
            return tokenValue;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error generating and storing refresh token for user: {UserId}", userId);
            throw new AuthServerException(
                Constants.ErrorCodes.ServerError,
                "Refresh token generation failed",
                500,
                null,
                null,
                ex);
        }
    }

    /// <summary>
    /// Returns the effective access token lifetime: client-specific setting if configured,
    /// otherwise the global default.
    /// </summary>
    private int GetAccessTokenLifetime(Client? client)
        => client?.AccessTokenLifetime > 0 ? client.AccessTokenLifetime : _options.AccessTokenLifetimeSeconds;

    /// <summary>
    /// Returns the effective refresh token lifetime: client-specific setting if configured,
    /// otherwise the global default.
    /// </summary>
    private int GetRefreshTokenLifetime(Client? client)
        => client?.RefreshTokenLifetime > 0 ? client.RefreshTokenLifetime : _options.RefreshTokenLifetimeSeconds;

    /// <summary>
    /// Generates a cryptographically secure token value
    /// </summary>
    private static string GenerateTokenValue()
    {
        var bytes = new byte[32];
        using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
        {
            rng.GetBytes(bytes);
        }
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// Hashes a token value using SHA256
    /// </summary>
    private static string HashToken(string token)
    {
        using (var sha256 = System.Security.Cryptography.SHA256.Create())
        {
            var hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(token));
            return Convert.ToBase64String(hash);
        }
    }

    /// <summary>
    /// Validates client secret
    /// </summary>
    public bool ValidateClientSecret(Client client, string? providedSecret)
    {
        if (!client.IsConfidential)
            return true;

        if (string.IsNullOrWhiteSpace(providedSecret))
            return false;

        try
        {
            return ClientSecretVerifier.Verify(providedSecret, client.ClientSecretHash);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error validating client secret for client: {ClientId}", client.ClientId);
            return false;
        }
    }

    /// <summary>
    /// Hashes a client secret using SHA256
    /// </summary>
    public string HashClientSecret(string secret)
    {
        return ClientSecretVerifier.Hash(secret);
    }

}