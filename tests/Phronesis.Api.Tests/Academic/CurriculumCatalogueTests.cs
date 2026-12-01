using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Academic;
using Phronesis.Domain.Academic;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Academic;

/// <summary>The curriculum is data (P4.1): seeded with the Phase 3 list and its codes, and read by onboarding.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class CurriculumCatalogueTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task SetSubjectArchived(string code, bool archived)
    {
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
            var subject = await db.Set<Subject>().SingleAsync(s => s.Code == code, Ct);
            if (archived)
            {
                subject.Archive();
            }
            else
            {
                subject.Restore();
            }

            await db.SaveChangesAsync(Ct);
        }

        factory.Services.GetRequiredService<ICurriculumCatalogue>().Invalidate();
    }

    [Fact]
    public async Task The_seeded_curriculum_serves_both_school_levels_with_the_phase_3_codes()
    {
        var reference = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/v1/reference", Ct);

        reference.GetProperty("levels").EnumerateArray().Select(l => l.GetProperty("code").GetString()).ShouldBe(["junior_school", "senior_school"]);
        var grades = reference.GetProperty("grades").EnumerateArray().ToList();
        grades.Select(g => g.GetProperty("number").GetInt32()).ShouldBe([7, 8, 9, 10, 11, 12]);
        grades[0].GetProperty("level").GetString().ShouldBe("junior_school");
        grades[3].GetProperty("subjects").EnumerateArray().Select(s => s.GetProperty("code").GetString()).ShouldContain("chemistry");
        grades[0].GetProperty("subjects").EnumerateArray().Select(s => s.GetProperty("code").GetString()).ShouldContain("integrated_science");
    }

    [Fact]
    public async Task Archiving_a_subject_stops_new_choices_but_keeps_existing_learners_intact()
    {
        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        (await learner.PutAsJsonAsync("/api/v1/me/learner-profile", new { dateOfBirth = "2012-03-14", grade = 8, countyCode = 22, subjects = new[] { "english", "social_studies" } }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        await SetSubjectArchived("social_studies", archived: true);
        try
        {
            var reference = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/v1/reference", Ct);
            reference.GetProperty("grades")[1].GetProperty("subjects").EnumerateArray().Select(s => s.GetProperty("code").GetString())
                .ShouldNotContain("social_studies");

            (await learner.GetFromJsonAsync<JsonElement>("/api/v1/me/learner-profile", Ct)).GetProperty("subjects").EnumerateArray()
                .Select(s => s.GetString()).ShouldContain("social_studies", "their record keeps it");

            var refused = await learner.PutAsJsonAsync("/api/v1/me/learner-profile", new { dateOfBirth = "2012-03-14", grade = 8, countyCode = 22, subjects = new[] { "social_studies" } }, Ct);
            (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("subjects")[0].GetString()
                .ShouldBe("Choose subjects offered in your grade.");
        }
        finally
        {
            await SetSubjectArchived("social_studies", archived: false);
        }
    }

    [Fact]
    public async Task The_seeder_never_overwrites_the_curriculum_once_it_exists()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var before = await db.Set<Subject>().CountAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        (await db.Set<Subject>().CountAsync(Ct)).ShouldBe(before);
        (await db.Set<Subject>().CountAsync(s => s.Code == "english", Ct)).ShouldBe(1);
    }
}
