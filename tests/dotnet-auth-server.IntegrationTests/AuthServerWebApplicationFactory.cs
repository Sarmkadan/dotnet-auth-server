#nullable enable

namespace DotnetAuthServer.IntegrationTests;

using System.Security.Cryptography;
using DotnetAuthServer.Data;
using DotnetAuthServer.Data.Repositories;
using DotnetAuthServer.Domain.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Hosts the real authorization server in-process (TestServer, no sockets) with the production
/// DI graph, middleware and in-memory repositories. Credentials and the signing key are generated
/// per instance and never leave the test run.
/// </summary>
public sealed class AuthServerWebApplicationFactory : WebApplicationFactory<Program>
{
    /// <summary>Public client used by the tests; it is registered during <see cref="SeedAsync"/>.</summary>
    public const string ClientId = "integration-test-client";

    /// <summary>Resource owner used for the password grant.</summary>
    public const string Username = "integration-test-user";

    private readonly string _signingKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));

    /// <summary>Password of the seeded user. Generated per instance; not stored anywhere persistent.</summary>
    public string Password { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));

    /// <inheritdoc />
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DotnetAuthServer:AuthServer:IssuerUrl"] = "https://localhost",
                ["DotnetAuthServer:AuthServer:JwtSigningKey"] = _signingKey,
            });
        });
    }

    /// <summary>
    /// Registers the test client and creates the test user. The password is stored as a bcrypt hash,
    /// the format the password grant verifies; <see cref="UserStore"/> hashes differently.
    /// </summary>
    public async Task SeedAsync()
    {
        using var scope = Services.CreateScope();

        var clients = scope.ServiceProvider.GetRequiredService<IClientRepository>();
        await clients.CreateAsync(new Client
        {
            ClientId = ClientId,
            ClientName = "Integration test client",
            IsConfidential = false,
            IsActive = true,
            AllowedGrantTypes = ["password", "refresh_token"],
            AllowedScopes = ["openid", "profile"],
        });

        var users = scope.ServiceProvider.GetRequiredService<IUserRepository>();
        await users.CreateAsync(new User
        {
            UserId = Guid.NewGuid().ToString(),
            Username = Username,
            Email = "integration-test-user@example.test",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password, workFactor: 12),
            IsActive = true,
            EmailVerified = false,
            CreatedAt = DateTime.UtcNow,
        });
    }

    /// <summary>
    /// Returns every refresh token stored for the seeded user, across all families.
    /// </summary>
    public async Task<IReadOnlyList<RefreshToken>> GetRefreshTokensAsync()
    {
        using var scope = Services.CreateScope();
        var userId = await GetUserIdAsync(scope.ServiceProvider);
        var repository = scope.ServiceProvider.GetRequiredService<IRefreshTokenRepository>();
        return (await repository.GetByUserIdAsync(userId)).ToList();
    }

    /// <summary>
    /// Moves the expiry of every stored refresh token of the seeded user into the past by the given amount,
    /// going through the repository so the change is persisted like any other update.
    /// </summary>
    public async Task ExpireRefreshTokensAsync(TimeSpan agoBy)
    {
        using var scope = Services.CreateScope();
        var userId = await GetUserIdAsync(scope.ServiceProvider);
        var repository = scope.ServiceProvider.GetRequiredService<IRefreshTokenRepository>();

        foreach (var token in await repository.GetByUserIdAsync(userId))
        {
            token.ExpiresAt = DateTime.UtcNow - agoBy;
            await repository.UpdateAsync(token);
        }
    }

    private static async Task<string> GetUserIdAsync(IServiceProvider services)
    {
        var users = services.GetRequiredService<UserStore>();
        var user = await users.FindByUsernameAsync(Username)
            ?? throw new InvalidOperationException("Seeded test user was not found.");
        return user.UserId;
    }
}
