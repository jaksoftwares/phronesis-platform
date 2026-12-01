using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.People;

/// <summary>An applicant fills in steps 1 and 2 of the application to teach (P3.4, P3.5, P3.F2).</summary>
[Collection(nameof(SharedDatabase))]
public sealed class TeacherApplicationTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Path = "/api/v1/me/teacher-application";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await SetReleased(true);
    }

    public async ValueTask DisposeAsync() => await SetReleased(false);

    private async Task SetReleased(bool enabled)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = {enabled} WHERE key = 'teacher-applications'", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private static object Details(string born = "1990-05-02", string phone = "0712 345 678", string? tsc = "123456") => new
    {
        dateOfBirth = born,
        countyCode = 47,
        phoneNumber = phone,
        bio = "I have taught Mathematics and Integrated Science in Nairobi secondary schools for eight years.",
        yearsOfExperience = 8,
        tscNumber = tsc,
        qualifications = new[] { new { title = "BEd (Science)", institution = "Kenyatta University", yearCompleted = 2015 } },
    };

    private static object Competences(params (int Grade, string Subject)[] pairs) =>
        new { competences = pairs.Select(p => new { grade = p.Grade, subjectCode = p.Subject }).ToArray() };

    [Fact]
    public async Task An_applicant_fills_in_their_details_then_what_they_can_teach()
    {
        var (teacher, _) = await factory.SignInAsAsync(Roles.Teacher);

        var before = await teacher.GetFromJsonAsync<JsonElement>(Path, Ct);
        before.GetProperty("started").GetBoolean().ShouldBeFalse();
        before.GetProperty("isEditable").GetBoolean().ShouldBeTrue();

        var saved = await teacher.PutAsJsonAsync($"{Path}/details", Details(), Ct);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        var afterDetails = await Body(saved);
        afterDetails.GetProperty("started").GetBoolean().ShouldBeTrue();
        afterDetails.GetProperty("status").GetString().ShouldBe("Draft");
        afterDetails.GetProperty("teacherStatus").GetString().ShouldBe("Applicant");
        afterDetails.GetProperty("details").GetProperty("phoneNumber").GetString().ShouldBe("+254712345678");
        afterDetails.GetProperty("history").EnumerateArray().ShouldHaveSingleItem().GetProperty("byYou").GetBoolean().ShouldBeTrue();

        (await teacher.PutAsJsonAsync($"{Path}/competences", Competences((8, "mathematics"), (7, "integrated_science"), (8, "mathematics")), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        var now = await teacher.GetFromJsonAsync<JsonElement>(Path, Ct);
        now.GetProperty("competences").EnumerateArray().Select(c => $"{c.GetProperty("grade").GetInt32()}:{c.GetProperty("subjectCode").GetString()}")
            .ShouldBe(["7:integrated_science", "8:mathematics"]);
        now.GetProperty("details").GetProperty("qualifications")[0].GetProperty("institution").GetString().ShouldBe("Kenyatta University");
        now.GetProperty("details").GetProperty("countyCode").GetInt32().ShouldBe(47);
    }

    [Fact]
    public async Task Details_are_checked()
    {
        var (teacher, _) = await factory.SignInAsAsync(Roles.Teacher);

        var minor = await Body(await teacher.PutAsJsonAsync($"{Path}/details", Details(born: DateTime.UtcNow.AddYears(-16).ToString("yyyy-MM-dd"), phone: "123", tsc: "AB12"), Ct));
        minor.GetProperty("code").GetString().ShouldBe("common.validation_failed");
        minor.GetProperty("errors").EnumerateObject().Select(e => e.Name).ShouldBe(["dateOfBirth", "phoneNumber", "tscNumber"], ignoreOrder: true);

        var empty = await Body(await teacher.PutAsJsonAsync($"{Path}/details", new
        {
            dateOfBirth = "1990-05-02", countyCode = 99, phoneNumber = "0712345678", bio = "Short.", yearsOfExperience = 70, tscNumber = (string?)null,
            qualifications = new[] { new { title = " ", institution = "", yearCompleted = 2015 } },
        }, Ct));
        empty.GetProperty("errors").EnumerateObject().Select(e => e.Name)
            .ShouldBe(["countyCode", "bio", "yearsOfExperience", "qualifications[0].title", "qualifications[0].institution"], ignoreOrder: true);

        (await teacher.GetFromJsonAsync<JsonElement>(Path, Ct)).GetProperty("started").GetBoolean().ShouldBeFalse("nothing is kept from a refused save");
    }

    [Fact]
    public async Task Competences_come_after_the_details_and_must_be_offered_in_the_grade()
    {
        var (teacher, _) = await factory.SignInAsAsync(Roles.Teacher);

        (await Code(await teacher.PutAsJsonAsync($"{Path}/competences", Competences((8, "mathematics")), Ct))).ShouldBe("people.teacher_details_first");

        await teacher.PutAsJsonAsync($"{Path}/details", Details(), Ct);
        (await Code(await teacher.PutAsJsonAsync($"{Path}/competences", Competences((7, "chemistry")), Ct))).ShouldBe("common.validation_failed", "Chemistry is a Senior School subject");
        (await Code(await teacher.PutAsJsonAsync($"{Path}/competences", Competences(), Ct))).ShouldBe("common.validation_failed");
    }

    [Fact]
    public async Task Nothing_can_be_changed_while_the_application_is_with_the_reviewers()
    {
        var (teacher, user) = await factory.SignInAsAsync(Roles.Teacher);
        await teacher.PutAsJsonAsync($"{Path}/details", Details(), Ct);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
            var application = await db.Set<TeacherApplication>().SingleAsync(a => a.TeacherUserId == user.Id, Ct);
            application.Submit(DateTimeOffset.UtcNow).IsSuccess.ShouldBeTrue();
            await db.SaveChangesAsync(Ct);
        }

        var refused = await teacher.PutAsJsonAsync($"{Path}/details", Details(), Ct);
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await Code(refused)).ShouldBe("people.application_not_editable");

        var shown = await teacher.GetFromJsonAsync<JsonElement>(Path, Ct);
        shown.GetProperty("status").GetString().ShouldBe("Submitted");
        shown.GetProperty("isEditable").GetBoolean().ShouldBeFalse();
        shown.GetProperty("history").GetArrayLength().ShouldBe(2);
    }

    [Fact]
    public async Task The_application_is_hidden_until_teacher_applications_are_released()
    {
        var (teacher, _) = await factory.SignInAsAsync(Roles.Teacher);
        await SetReleased(false);
        try
        {
            (await teacher.GetAsync(Path, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
        finally
        {
            await SetReleased(true);
        }
    }
}
