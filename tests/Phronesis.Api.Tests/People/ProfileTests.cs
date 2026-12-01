using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.People;

/// <summary>Learner and guardian details: onboarding, the admission number and the reference lists.</summary>
[Collection(nameof(SharedDatabase))]
public sealed class ProfileTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static Task<HttpResponseMessage> SaveLearner(HttpClient client, string dateOfBirth = "2013-05-04", int grade = 8, int countyCode = 22, params string[] subjects) =>
        client.PutAsJsonAsync("/api/v1/me/learner-profile", new { dateOfBirth, grade, countyCode, subjects = subjects.Length == 0 ? ["english", "mathematics"] : subjects }, Ct);

    [Fact]
    public async Task A_new_learner_is_asked_for_their_details_and_gets_an_admission_number_once()
    {
        var (client, _) = await factory.SignInAsAsync(Roles.Learner);
        var me = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct);
        me.GetProperty("profilesToComplete").EnumerateArray().Select(e => e.GetString()).ShouldBe(["learner"]);
        (await client.GetAsync("/api/v1/me/learner-profile", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var saved = await SaveLearner(client);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        var profile = await Body(saved);
        var admission = profile.GetProperty("admissionNumber").GetString()!;
        admission.ShouldMatch(@"^PH\d{2}-\d{6}$");
        profile.GetProperty("isMinor").GetBoolean().ShouldBeTrue();

        var changed = await Body(await SaveLearner(client, grade: 9, subjects: ["integrated_science"]));
        changed.GetProperty("admissionNumber").GetString().ShouldBe(admission, "issued once");
        changed.GetProperty("id").GetGuid().ShouldBe(profile.GetProperty("id").GetGuid(), "one canonical learner ID");
        changed.GetProperty("grade").GetInt32().ShouldBe(9);

        (await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct)).GetProperty("profilesToComplete").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Admission_numbers_are_never_repeated()
    {
        var numbers = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var (client, _) = await factory.SignInAsAsync(Roles.Learner);
            numbers.Add((await Body(await SaveLearner(client))).GetProperty("admissionNumber").GetString()!);
        }

        numbers.Distinct().Count().ShouldBe(3);
    }

    [Fact]
    public async Task Learner_details_are_checked_against_the_grade_and_county_lists()
    {
        var (client, _) = await factory.SignInAsAsync(Roles.Learner);

        var wrong = await SaveLearner(client, grade: 8, countyCode: 48, subjects: ["chemistry"]);

        wrong.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var errors = (await Body(wrong)).GetProperty("errors");
        errors.GetProperty("countyCode")[0].GetString().ShouldBe("Choose your county.");
        errors.GetProperty("subjects")[0].GetString().ShouldBe("Choose subjects offered in your grade.");
        (await Body(await SaveLearner(client, dateOfBirth: "2024-01-01"))).GetProperty("errors").GetProperty("dateOfBirth")[0]
            .GetString().ShouldBe("Check the date of birth.");
    }

    [Fact]
    public async Task A_guardian_gives_a_county_and_phone_number()
    {
        var (client, _) = await factory.SignInAsAsync(Roles.Guardian);
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct)).GetProperty("profilesToComplete")[0].GetString().ShouldBe("guardian");

        (await client.PutAsJsonAsync("/api/v1/me/guardian-profile", new { countyCode = 22, phoneNumber = "12345" }, Ct)).StatusCode
            .ShouldBe(HttpStatusCode.BadRequest);
        var saved = await client.PutAsJsonAsync("/api/v1/me/guardian-profile", new { countyCode = 22, phoneNumber = "0722 000 111" }, Ct);

        saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Body(saved)).GetProperty("phoneNumber").GetString().ShouldBe("+254722000111");
        (await client.GetFromJsonAsync<JsonElement>("/api/v1/me/guardian-profile", Ct)).GetProperty("countyCode").GetInt32().ShouldBe(22);
    }

    [Fact]
    public async Task Staff_are_not_asked_for_learner_details()
    {
        var (client, _) = await factory.SignInAsAsync(Roles.SuperAdmin);

        (await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me", Ct)).GetProperty("profilesToComplete").GetArrayLength().ShouldBe(0);
        (await client.GetAsync("/api/v1/me/learner-profile", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_reference_lists_are_public()
    {
        var data = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/v1/reference", Ct);

        data.GetProperty("counties").GetArrayLength().ShouldBe(47);
        var grade7 = data.GetProperty("grades")[0];
        grade7.GetProperty("number").GetInt32().ShouldBe(7);
        grade7.GetProperty("level").GetString().ShouldBe("junior_school");
        grade7.GetProperty("subjects").EnumerateArray().Select(s => s.GetProperty("code").GetString()).ShouldContain("integrated_science");
    }
}
