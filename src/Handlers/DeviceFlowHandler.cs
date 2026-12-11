#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotnetAuthServer.Handlers;

using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Handler for OAuth2 Device Flow (RFC 8628).
/// Enables authorization for devices with limited input capabilities (smart TVs, printers, etc.)
/// or devices that lack a suitable browser.
/// </summary>
public sealed class DeviceFlowHandler
{
    private readonly IDeviceFlowSessionStore _sessionStore;
    private readonly ILogger<DeviceFlowHandler> _logger;

    private const int DeviceCodeLength = 16;

    /// <summary>
    /// Minimum length of generated user codes. RFC 8628 recommends enough entropy
    /// to resist guessing; 8 characters from a base-20 alphabet yields ~34.6 bits.
    /// </summary>
    private const int UserCodeLength = 8;

    private const int ExpirationSeconds = 600; // 10 minutes

    /// <summary>
    /// Minimum interval, in seconds, the client must wait between polls. Polling
    /// faster than this results in a <c>slow_down</c> error per RFC 8628 section 3.5.
    /// </summary>
    private const int MinPollIntervalSeconds = 5;

    /// <summary>
    /// Unambiguous base-20 alphabet used for user codes: excludes visually confusable
    /// characters (0/O, 1/I, and other easily-mistaken letters) so codes are easy to
    /// transcribe by hand.
    /// </summary>
    private const string UserCodeAlphabet = "ABCDEFGHJKLMNPQRTUVW";

    /// <summary>
    /// Initializes a new instance of the <see cref="DeviceFlowHandler"/> class.
    /// </summary>
    /// <param name="sessionStore">Store that holds device flow sessions between requests.</param>
    /// <param name="logger">Logger used to record device flow activity.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="sessionStore"/> or <paramref name="logger"/> is <c>null</c>.</exception>
    public DeviceFlowHandler(IDeviceFlowSessionStore sessionStore, ILogger<DeviceFlowHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(sessionStore);
        ArgumentNullException.ThrowIfNull(logger);

        _sessionStore = sessionStore;
        _logger = logger;
    }

    /// <summary>
    /// Initiates a device flow authorization request.
    /// Returns device code and user code to display to user.
    /// </summary>
    /// <param name="clientId">Identifier of the client initiating the flow.</param>
    /// <param name="scope">Optional space-delimited list of requested scopes.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The device code, user code and polling parameters to return to the client.</returns>
    /// <exception cref="ArgumentException"><paramref name="clientId"/> is null or empty.</exception>
    public async Task<DeviceFlowInitiation> InitiateFlowAsync(
        string clientId,
        string? scope = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(clientId);

        var deviceCode = GenerateDeviceCode();
        var userCode = GenerateUserCode();

        var session = new DeviceFlowSession
        {
            DeviceCode = deviceCode,
            UserCode = userCode,
            ClientId = clientId,
            Scope = scope,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddSeconds(ExpirationSeconds),
            Status = DeviceFlowStatus.Pending,
            LastPolledAt = null
        };

        await _sessionStore.CreateSessionAsync(session, cancellationToken);

        _logger.LogInformation(
            "Device flow initiated: user_code={UserCode} device_code_prefix={DeviceCodePrefix} client={ClientId} expires_in={ExpiresIn}s",
            userCode,
            deviceCode.Substring(0, Math.Min(4, deviceCode.Length)),
            clientId,
            ExpirationSeconds);

        return new DeviceFlowInitiation
        {
            DeviceCode = deviceCode,
            UserCode = userCode,
            ExpiresIn = ExpirationSeconds,
            Interval = MinPollIntervalSeconds
        };
    }

    /// <summary>
    /// Completes a device flow by authorizing it after user verification.
    /// </summary>
    /// <param name="userCode">The user-facing code the user entered.</param>
    /// <param name="userId">Identifier of the user granting authorization.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns><c>true</c> if the flow was pending and is now approved; otherwise <c>false</c>.</returns>
    /// <exception cref="ArgumentException"><paramref name="userCode"/> or <paramref name="userId"/> is null or empty.</exception>
    public async Task<bool> ApproveDeviceFlowAsync(string userCode, string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(userCode);
        ArgumentException.ThrowIfNullOrEmpty(userId);

        var normalizedUserCode = NormalizeUserCode(userCode);
        if (normalizedUserCode == null)
        {
            _logger.LogWarning("Device flow approval failed: user code contains invalid characters");
            return false;
        }

        var session = await _sessionStore.GetByUserCodeAsync(normalizedUserCode, cancellationToken);
        if (session is null)
        {
            _logger.LogWarning("Device flow approval failed: user code not found");
            return false;
        }

        if (session.Status != DeviceFlowStatus.Pending)
        {
            _logger.LogWarning("Cannot approve device flow with status: {Status}", session.Status);
            return false;
        }

        session.Status = DeviceFlowStatus.Approved;
        session.UserId = userId;
        session.ApprovedAt = DateTime.UtcNow;
        await _sessionStore.UpdateSessionAsync(session, cancellationToken);

        _logger.LogInformation(
            "Device flow approved: user_code={UserCode} user={UserId}",
            userCode,
            userId);

        return true;
    }

    /// <summary>
    /// Denies a device flow authorization.
    /// </summary>
    /// <param name="userCode">The user-facing code the user entered.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns><c>true</c> if a matching session was found and denied; otherwise <c>false</c>.</returns>
    /// <exception cref="ArgumentException"><paramref name="userCode"/> is null or empty.</exception>
    public async Task<bool> DenyDeviceFlowAsync(string userCode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(userCode);

        var normalizedUserCode = NormalizeUserCode(userCode);
        if (normalizedUserCode == null)
        {
            _logger.LogWarning("Device flow denial failed: user code contains invalid characters");
            return false;
        }

        var session = await _sessionStore.GetByUserCodeAsync(normalizedUserCode, cancellationToken);
        if (session is null)
            return false;

        session.Status = DeviceFlowStatus.Denied;
        await _sessionStore.UpdateSessionAsync(session, cancellationToken);

        _logger.LogInformation("Device flow denied: user_code={UserCode}", userCode);

        return true;
    }

    /// <summary>
    /// Polls the status of a device flow authorization.
    /// Used by the device to check if user has authorized it.
    /// </summary>
    /// <remarks>
    /// When the session has been approved, this call issues the result and removes the session
    /// through the store's atomic remove, so the device code cannot be redeemed a second time by a
    /// concurrent poll (RFC 8628 single-use device code semantics).
    /// </remarks>
    /// <param name="deviceCode">The device code returned by <see cref="InitiateFlowAsync"/>.</param>
    /// <param name="clientId">
    /// Client presenting the poll. When not <c>null</c>, it must match the client that initiated the flow;
    /// a mismatch is reported as <c>invalid_device_code</c> without consuming or throttling the session.
    /// </param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The poll result, including any error code the device should act on.</returns>
    /// <exception cref="ArgumentException"><paramref name="deviceCode"/> is null or empty.</exception>
    public async Task<DeviceFlowPollResult> PollDeviceFlowAsync(
        string deviceCode,
        string? clientId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(deviceCode);

        _logger.LogDebug("Device flow poll received: device_code_prefix={DeviceCodePrefix}",
            deviceCode.Substring(0, Math.Min(4, deviceCode.Length)));

        var session = await _sessionStore.GetByDeviceCodeAsync(deviceCode, cancellationToken);
        if (session is null || (clientId is not null && !string.Equals(session.ClientId, clientId, StringComparison.Ordinal)))
        {
            return new DeviceFlowPollResult
            {
                Status = DeviceFlowStatus.Unknown,
                Error = "invalid_device_code"
            };
        }

        var now = DateTime.UtcNow;

        if (session.ExpiresAt < now)
        {
            await _sessionStore.RemoveSessionAsync(deviceCode, cancellationToken);
            _logger.LogInformation("Expired device flow removed: user_code={UserCode} device_code_prefix={DeviceCodePrefix} client={ClientId}",
                session.UserCode,
                session.DeviceCode.Substring(0, Math.Min(4, session.DeviceCode.Length)),
                session.ClientId);
            return new DeviceFlowPollResult
            {
                Status = DeviceFlowStatus.Expired,
                Error = "expired_token"
            };
        }

        var previousPoll = Interlocked.Exchange(ref session.LastPolledAtTicks, now.Ticks);
        if (previousPoll != 0)
        {
            var elapsed = now - new DateTime(previousPoll, DateTimeKind.Utc);
            if (elapsed.TotalSeconds < MinPollIntervalSeconds)
            {
                _logger.LogWarning("Device flow poll too fast: client={ClientId}. Returning slow_down.", session.ClientId);
                return new DeviceFlowPollResult
                {
                    Status = session.Status,
                    Error = "slow_down"
                };
            }
        }

        if (session.Status == DeviceFlowStatus.Approved)
        {
            // Single-use redemption: only the poll whose remove succeeds issues the tokens;
            // any concurrent poll sees the session as gone.
            if (!await _sessionStore.RemoveSessionAsync(deviceCode, cancellationToken))
            {
                return new DeviceFlowPollResult
                {
                    Status = DeviceFlowStatus.Unknown,
                    Error = "invalid_device_code"
                };
            }

            _logger.LogInformation("Device flow redeemed: user_code={UserCode} device_code_prefix={DeviceCodePrefix} client={ClientId}",
                session.UserCode,
                session.DeviceCode.Substring(0, Math.Min(4, session.DeviceCode.Length)),
                session.ClientId);

            return new DeviceFlowPollResult
            {
                Status = session.Status,
                UserId = session.UserId,
                Scope = session.Scope
            };
        }

        if (session.Status is DeviceFlowStatus.Denied)
        {
            await _sessionStore.RemoveSessionAsync(deviceCode, cancellationToken);
        }

        return new DeviceFlowPollResult
        {
            Status = session.Status,
            UserId = session.UserId,
            Scope = session.Scope
        };
    }

    /// <summary>
    /// Removes a device flow session, e.g. after a client abandons the flow.
    /// </summary>
    /// <param name="deviceCode">The device code identifying the session to remove.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <exception cref="ArgumentException"><paramref name="deviceCode"/> is null or empty.</exception>
    public async Task CompleteDeviceFlowAsync(string deviceCode, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(deviceCode);
        await _sessionStore.RemoveSessionAsync(deviceCode, cancellationToken);
    }

    /// <summary>
    /// Generates a cryptographically random device code using an unreserved URL-safe
    /// alphabet, opaque to the end user.
    /// </summary>
    private static string GenerateDeviceCode() =>
        GenerateCode(DeviceCodeLength, "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789");

    /// <summary>
    /// Generates a user-facing code from the unambiguous alphabet, sized for manual
    /// transcription and sufficient entropy against brute-force guessing.
    /// </summary>
    private static string GenerateUserCode() =>
        GenerateCode(UserCodeLength, UserCodeAlphabet);

    private static string GenerateCode(int length, string alphabet)
    {
        Span<char> buffer = length <= 64 ? stackalloc char[length] : new char[length];
        for (var i = 0; i < length; i++)
        {
            buffer[i] = alphabet[System.Security.Cryptography.RandomNumberGenerator.GetInt32(alphabet.Length)];
        }

        return new string(buffer);
    }

    /// <summary>
    /// Normalizes a user code input per RFC 8628 section 6.1 for comparison with the stored user code.
    /// Trims, uppercases (invariant), removes spaces and hyphens, and validates that all characters
    /// belong to the UserCodeAlphabet. Returns null if the input contains invalid characters.
    /// </summary>
    /// <param name="input">The user code as entered by the user (may contain spaces, hyphens, and lowercase letters).</param>
    /// <returns>
    /// The normalized user code (uppercase, no spaces/hyphens, and only containing characters from the UserCodeAlphabet)
    /// if the input is valid; otherwise, null.
    /// </returns>
    private static string? NormalizeUserCode(string input)
    {
        if (input == null)
            return null;

        // Trim
        var trimmed = input.Trim();
        if (trimmed.Length == 0)
            return null;

        // Uppercase invariant
        var upper = trimmed.ToUpperInvariant();

        // Remove spaces and hyphens
        var withoutSeparators = upper.Replace(" ", "").Replace("-", "");

        // Check that every character is in the UserCodeAlphabet
        foreach (char c in withoutSeparators)
        {
            if (UserCodeAlphabet.IndexOf(c) == -1)
                return null;
        }

        return withoutSeparators;
    }
}

/// <summary>
/// Device flow initiation response.
/// </summary>
public sealed class DeviceFlowInitiation
{
    /// <summary>
    /// Opaque device code the client uses to poll for the token.
    /// </summary>
    public string DeviceCode { get; set; } = string.Empty;

    /// <summary>
    /// Short code the user enters on the verification page.
    /// </summary>
    public string UserCode { get; set; } = string.Empty;

    /// <summary>
    /// URI where the user goes to enter the user code.
    /// </summary>
    public string VerificationUri { get; set; } = string.Empty;

    /// <summary>
    /// Lifetime of the device and user codes, in seconds.
    /// </summary>
    public int ExpiresIn { get; set; }

    /// <summary>
    /// Minimum number of seconds the client must wait between polls.
    /// </summary>
    public int Interval { get; set; }

    /// <summary>
    /// Current status of the device flow authorization.
    /// </summary>
    public DeviceFlowStatus Status { get; set; }

    /// <summary>
    /// Returns a string representation of this initiation response.
    /// </summary>
    /// <returns>A string representation of the response.</returns>
    public override string ToString() =>
        $"DeviceFlowInitiation {{ DeviceCode = {DeviceCode}, UserCode = {UserCode}, VerificationUri = {VerificationUri}, ExpiresIn = {ExpiresIn}, Interval = {Interval}, Status = {Status} }}";
}

/// <summary>
/// Result of polling a device flow.
/// </summary>
public sealed class DeviceFlowPollResult
{
    /// <summary>
    /// Status of the device flow at the time of polling.
    /// </summary>
    public DeviceFlowStatus Status { get; set; }

    /// <summary>
    /// Identifier of the user who approved the flow, when approved.
    /// </summary>
    public string? UserId { get; set; }

    /// <summary>
    /// Granted scope, when approved.
    /// </summary>
    public string? Scope { get; set; }

    /// <summary>
    /// Error code describing why polling did not yield a token, if any.
    /// </summary>
    public string? Error { get; set; }
}

/// <summary>
/// Device flow authorization session.
/// </summary>
public sealed class DeviceFlowSession
{
    /// <summary>
    /// Opaque device code the client uses to poll for the token.
    /// </summary>
    public string DeviceCode { get; set; } = string.Empty;

    /// <summary>
    /// Short code the user enters on the verification page.
    /// </summary>
    public string UserCode { get; set; } = string.Empty;

    /// <summary>
    /// Identifier of the client that initiated the flow.
    /// </summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>
    /// Requested scope, if any.
    /// </summary>
    public string? Scope { get; set; }

    /// <summary>
    /// Identifier of the user who approved the flow, if approved.
    /// </summary>
    public string? UserId { get; set; }

    /// <summary>
    /// UTC time at which the session was created.
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// UTC time at which the session expires.
    /// </summary>
    public DateTime ExpiresAt { get; set; }

    /// <summary>
    /// UTC time at which the user approved the session, or null if not yet approved.
    /// </summary>
    public DateTime? ApprovedAt { get; set; }

    /// <summary>
    /// Current status of the device flow authorization.
    /// </summary>
    public DeviceFlowStatus Status { get; set; }

    /// <summary>
    /// Timestamp of the last poll for this session, as UTC ticks, used to enforce the
    /// minimum polling interval. Stored as ticks (rather than <see cref="DateTime"/>) so
    /// it can be updated atomically via <see cref="Interlocked.Exchange(ref long, long)"/>.
    /// </summary>
    public long LastPolledAtTicks;

    /// <summary>
    /// Convenience accessor for the last poll time, or <see langword="null"/> if the
    /// session has not yet been polled.
    /// </summary>
    public DateTime? LastPolledAt
    {
        get => LastPolledAtTicks == 0 ? null : new DateTime(LastPolledAtTicks, DateTimeKind.Utc);
        set => LastPolledAtTicks = value?.Ticks ?? 0;
    }
}

/// <summary>
/// Status of a device flow authorization.
/// </summary>
public enum DeviceFlowStatus
{
    /// <summary>
    /// The status could not be determined, for example because the device code is not recognized.
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// The user has not yet approved or denied the request.
    /// </summary>
    Pending = 1,

    /// <summary>
    /// The user approved the request.
    /// </summary>
    Approved = 2,

    /// <summary>
    /// The user denied the request.
    /// </summary>
    Denied = 3,

    /// <summary>
    /// The device code expired before the request was approved.
    /// </summary>
    Expired = 4
}
