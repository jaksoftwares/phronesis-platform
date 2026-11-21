using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Infrastructure.Identity;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Identity;

[Collection(nameof(SharedDatabase))]
public sealed class SuperAdminBootstrapTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private const string Password = "a long and memorable sentence";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database.ExecuteSqlRawAsync(
            "DELETE FROM access.user_roles r USING access.roles x WHERE r.role_id = x.id AND x.key = 'super_admin'", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<int> Run(string email, string? password = Password, string name = "Owner")
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SuperAdminBootstrap>().RunAsync(email, name, password, Ct);
    }

    [Fact]
    public async Task Creates_one_active_super_admin_who_can_sign_in_and_then_refuses_to_run_again()
    {
        var email = $"owner-{Guid.NewGuid():N}@example.co.ke";

        (await Run(email, password: "too short")).ShouldBe(5);
        (await Run("not an email")).ShouldBe(6);
        (await Run(email)).ShouldBe(0);
        (await Run($"second-{Guid.NewGuid():N}@example.co.ke")).ShouldBe(4);

        var signIn = await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/sign-in", new { email, password = Password }, Ct);
        // The password is accepted; as staff, the Super Admin then sets up two-step verification.
        signIn.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        (await db.AuditEntries.CountAsync(e => e.Action == "access.super_admin_bootstrapped", Ct)).ShouldBeGreaterThanOrEqualTo(1);
    }
}
