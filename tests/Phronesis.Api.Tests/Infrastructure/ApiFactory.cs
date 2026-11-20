using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Phronesis.Api.Endpoints;
using Phronesis.Application.Authorization;
using Phronesis.Testing;

[assembly: AssemblyFixture(typeof(PostgresFixture))]

namespace Phronesis.Api.Tests.Infrastructure;

/// <summary>The real API in the Testing environment, with a test-only signing key.</summary>
public class ApiFactory(PostgresFixture postgres) : WebApplicationFactory<Program>
{
    public const string Issuer = "https://test.phronesis.local";
    public const string Audience = "phronesis-tests";
    public const string WebOrigin = "https://app.phronesis.test";
    public const string SigningKey = "test-signing-key-that-is-at-least-32-bytes-long";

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
        builder.UseSetting("Cors:AllowedOrigins:0", WebOrigin);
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

    public HttpClient CreateClientAs(Guid userId, params string[] permissions)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueToken(userId, permissions));
        return client;
    }

    /// <summary>A caller holding exactly <paramref name="role"/> as the catalogue defines it.</summary>
    public HttpClient CreateClientAs(Guid userId, RoleDefinition role)
    {
        ArgumentNullException.ThrowIfNull(role);
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", IssueToken(userId, role.Permissions, [role.Key]));
        return client;
    }

    public static string IssueToken(Guid userId, IEnumerable<string> permissions, IEnumerable<string>? roles = null)
    {
        var claims = new List<Claim> { new("sub", userId.ToString()) };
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
}

/// <summary>The API plus test-only endpoints, for exercising the HTTP pipeline end to end.</summary>
public sealed class ApiWithTestEndpointsFactory(PostgresFixture postgres) : ApiFactory(postgres)
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s => s.AddSingleton<IEndpointModule, TestEndpoints>());
    }
}
