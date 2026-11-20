using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Endpoints;
using Phronesis.Application.Features;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;
using Phronesis.Testing;
using Phronesis.Api.Tests.Infrastructure;

namespace Phronesis.Api.Tests;

/// <summary>An endpoint inside a releasable module, for testing the gate.</summary>
internal sealed class GatedEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api) =>
        api.MapGroup("/_gated").RequireFeature(Features.ExamStore)
            .MapGet("/papers", () => TypedResults.Ok("papers"))
            .RequireAuthorization(Phronesis.Api.Authorization.Policies.Authenticated);
}

public sealed class FeatureFlagFactory(PostgresFixture postgres) : ApiFactory(postgres)
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s => s.AddSingleton<IEndpointModule, GatedEndpoints>());
    }
}

[Collection(nameof(SharedDatabase))]
public sealed class FeatureFlagTests(FeatureFlagFactory factory) : IClassFixture<FeatureFlagFactory>, IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly Guid _admin = Guid.CreateVersion7();

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        await db.Database.ExecuteSqlRawAsync("DELETE FROM admin.feature_flags; DELETE FROM audit.entries;", Ct);
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private HttpClient Admin => factory.CreateClientAs(_admin, "admin.feature_flags");

    private Task<HttpResponseMessage> Set(string key, bool enabled) =>
        Admin.PutAsJsonAsync($"/api/v1/admin/feature-flags/{key}", new { enabled }, Ct);

    [Fact]
    public async Task Everything_starts_unreleased()
    {
        (await factory.CreateClient().GetFromJsonAsync<string[]>("/api/v1/features", Ct)).ShouldBeEmpty();

        var flags = await Admin.GetFromJsonAsync<JsonElement[]>("/api/v1/admin/feature-flags", Ct);
        flags!.Length.ShouldBe(Features.All.Count);
        flags.ShouldAllBe(f => !f.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Releasing_a_module_shows_it_in_navigation_and_opens_its_routes()
    {
        var anonymous = factory.CreateClient();
        var learner = factory.CreateClientAs(Guid.CreateVersion7());

        // Hidden: even an anonymous caller gets 404 (not 401), so nothing reveals the module exists.
        (await anonymous.GetAsync("/api/v1/_gated/papers", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await learner.GetAsync("/api/v1/_gated/papers", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var response = await Set("exam-store", true);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        body.GetProperty("changedBy").GetGuid().ShouldBe(_admin);

        (await anonymous.GetFromJsonAsync<string[]>("/api/v1/features", Ct)).ShouldBe(["exam-store"]);
        (await anonymous.GetAsync("/api/v1/_gated/papers", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await learner.GetAsync("/api/v1/_gated/papers", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await Set("exam-store", false)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await learner.GetAsync("/api/v1/_gated/papers", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Changes_are_audited_with_before_and_after()
    {
        await Set("classes", true);
        await Set("classes", true); // no change: only the generic "attempted" entry every audited command leaves

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        (await db.AuditEntries.CountAsync(Ct)).ShouldBe(2);
        var entry = await db.AuditEntries.SingleAsync(e => e.TargetId != null, Ct);
        entry.Action.ShouldBe("admin.feature_flags.set");
        entry.ActorUserId.ShouldBe(_admin);
        entry.TargetId.ShouldBe("classes");
        JsonDocument.Parse(entry.Before!).RootElement.GetProperty("enabled").GetBoolean().ShouldBeFalse();
        JsonDocument.Parse(entry.After!).RootElement.GetProperty("enabled").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Only_holders_of_the_permission_can_change_flags()
    {
        (await factory.CreateClientAs(Guid.CreateVersion7()).PutAsJsonAsync("/api/v1/admin/feature-flags/classes", new { enabled = true }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await factory.CreateClient().GetAsync("/api/v1/admin/feature-flags", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Unknown_features_are_rejected()
    {
        var response = await Set("time-travel", true);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("key")[0].GetString().ShouldBe("Unknown feature.");
    }

    [Fact]
    public async Task Seeding_twice_changes_nothing()
    {
        await Set("support", true);
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);

        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        (await db.Set<Phronesis.Domain.Admin.FeatureFlag>().CountAsync(Ct)).ShouldBe(Features.All.Count);
        (await db.Set<Phronesis.Domain.Admin.FeatureFlag>().SingleAsync(f => f.Key == "support", Ct)).Enabled.ShouldBeTrue();
    }
}
