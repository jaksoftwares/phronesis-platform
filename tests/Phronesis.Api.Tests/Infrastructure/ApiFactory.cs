using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Phronesis.Api.Endpoints;
using Phronesis.Application.Authorization;
using Phronesis.Application.Identity;
using Phronesis.Domain.Access;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Identity;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Testing;
using Phronesis.Testing.Builders;

[assembly: AssemblyFixture(typeof(PostgresFixture))]

namespace Phronesis.Api.Tests.Infrastructure;

/// <summary>The real API in the Testing environment, with a test-only signing key.</summary>
public class ApiFactory(PostgresFixture postgres) : WebApplicationFactory<Program>
{
    public const string Issuer = "https://test.phronesis.local";
    public const string Audience = "phronesis-tests";
    public const string WebOrigin = "https://app.phronesis.test";
    public const string SigningKey = "test-signing-key-that-is-at-least-32-bytes-long";

    /// <summary>Sessions named by hand-made tokens (<see cref="IssueToken"/>), treated as active.</summary>
    private static readonly ConcurrentDictionary<Guid, byte> SyntheticSessions = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Auth:Jwt:Issuer", Issuer);
        builder.UseSetting("Auth:Jwt:Audience", Audience);
        builder.UseSetting("Auth:Jwt:SigningKey", SigningKey);
        builder.UseSetting("Api:ExposeDocs", "true");
        builder.UseSetting("Database:ConnectionString", postgres.ConnectionString);
        builder.UseSetting("Storage:RootPath", StorageRoot);
        builder.UseSetting("Email:FromAddress", "noreply@test.phronesis.local");
        builder.UseSetting("Email:SmtpHost", "localhost");
        builder.UseSetting("Jobs:Enabled", "false");
        builder.UseSetting("Commerce:PaybillNumber", "123456");
        builder.UseSetting("Cors:AllowedOrigins:0", WebOrigin);
        builder.UseSetting("Web:BaseUrl", WebOrigin);
        builder.UseSetting("Mfa:SecretKey", Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 1)).ToArray()));
        // Every test request comes from one address; the limits themselves are tested with production values.
        builder.UseSetting("RateLimits:AuthPerMinute", "100000");
        builder.UseSetting("RateLimits:SessionPerMinute", "100000");
        builder.UseSetting("RateLimits:GlobalPerMinute", "1000000");
        builder.UseSetting("RateLimits:StoreFilesPerTenMinutes", "100000");

        builder.ConfigureTestServices(services =>
        {
            // Requests may say where they come from (TestClientAddress.Header): the test server has no client address.
            services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, TestClientAddress>();

            services.RemoveAll<ISessionStatusCache>();
            services.AddSingleton<CachedSessionStatus>();
            services.AddSingleton<ISessionStatusCache>(sp => new SyntheticAwareSessionStatus(sp.GetRequiredService<CachedSessionStatus>()));

            // Tests never call the real Have I Been Pwned service.
            services.RemoveAll<IBreachedPasswords>();
            services.AddSingleton<IBreachedPasswords, KnownBreachedPasswords>();

            // Nor the real video service (Bunny Stream).
            services.RemoveAll<Phronesis.Application.Content.IVideoHost>();
            services.AddSingleton<StandInVideoHost>();
            services.AddSingleton<Phronesis.Application.Content.IVideoHost>(sp => sp.GetRequiredService<StandInVideoHost>());
        });
    }

    public string StorageRoot { get; } = Path.Combine(Path.GetTempPath(), "phronesis-api-tests-" + Guid.NewGuid().ToString("N"));

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(StorageRoot))
        {
            Directory.Delete(StorageRoot, recursive: true);
        }
    }

    /// <summary>
    /// A caller with a hand-made token holding exactly <paramref name="permissions"/> and no stored account.
    /// For pipeline tests; authorization-matrix and identity tests use real accounts (<see cref="SignInAsAsync"/>).
    /// </summary>
    public HttpClient CreateClientAs(Guid userId, params string[] permissions)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueToken(userId, permissions));
        return client;
    }

    /// <summary>A hand-made token holding a role's catalogue permissions (no stored account).</summary>
    public HttpClient CreateClientAs(Guid userId, RoleDefinition role)
    {
        ArgumentNullException.ThrowIfNull(role);
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueToken(userId, role.Permissions, [role.Key]));
        return client;
    }

    /// <summary>
    /// A real, active account holding <paramref name="roles"/> (as stored in the database) with a real session,
    /// and a client carrying an access token issued exactly as sign-in issues it. Roles must be seeded.
    /// </summary>
    public async Task<(HttpClient Client, User User)> SignInAsAsync(params RoleDefinition[] roles)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var user = A.User().Build();
        db.Add(user);
        foreach (var role in roles)
        {
            var stored = await db.Set<Role>().SingleAsync(r => r.Key == role.Key);
            db.Add(RoleAssignment.Create(user.Id, stored, null, DateTimeOffset.UtcNow));
        }

        // As if signed in with two-step verification, which staff must always pass.
        var session = Session.Start(user.Id, RefreshTokens.Hash(RefreshTokens.Generate()), DateTimeOffset.UtcNow, "Tests", null, mfaVerified: true);
        db.Add(session);
        await db.SaveChangesAsync();

        var grants = await scope.ServiceProvider.GetRequiredService<IAccessGrantsReader>().ForUserAsync(user.Id, includeStaffRoles: true, CancellationToken.None);
        var token = scope.ServiceProvider.GetRequiredService<IAccessTokenIssuer>().Issue(user.Id, session.Id, grants);

        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
        return (client, user);
    }

    public static string IssueToken(Guid userId, IEnumerable<string> permissions, IEnumerable<string>? roles = null)
    {
        var sessionId = Guid.CreateVersion7();
        SyntheticSessions[sessionId] = 0;
        var claims = new List<Claim> { new("sub", userId.ToString()), new("sid", sessionId.ToString()) };
        claims.AddRange((roles ?? []).Select(r => new Claim("role", r)));
        claims.AddRange(permissions.Select(p => new Claim("perm", p)));
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256),
        });
    }

    /// <summary>Stands in for Have I Been Pwned: exactly <see cref="Breached"/> is "known from a breach".</summary>
    public sealed class KnownBreachedPasswords : IBreachedPasswords
    {
        public const string Breached = "breached password 123";

        public Task<bool?> IsBreachedAsync(string password, CancellationToken cancellationToken) =>
            Task.FromResult<bool?>(password == Breached);
    }

    /// <summary>Real session checks, except that sessions named by hand-made test tokens count as active.</summary>
    private sealed class SyntheticAwareSessionStatus(ISessionStatusCache real) : ISessionStatusCache
    {
        public Task<bool> IsActiveAsync(Guid sessionId, CancellationToken cancellationToken) =>
            SyntheticSessions.ContainsKey(sessionId) ? Task.FromResult(true) : real.IsActiveAsync(sessionId, cancellationToken);

        public void Forget(Guid sessionId) => real.Forget(sessionId);
    }
}

/// <summary>The API plus test-only endpoints, for exercising the HTTP pipeline end to end.</summary>
public sealed class ApiWithTestEndpointsFactory(PostgresFixture postgres) : ApiFactory(postgres)
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        // Production limits, so the rate-limit tests see real behaviour.
        builder.UseSetting("RateLimits:AuthPerMinute", "10");
        builder.UseSetting("RateLimits:SessionPerMinute", "30");
        builder.ConfigureTestServices(s => s.AddSingleton<IEndpointModule, TestEndpoints>());
    }
}
