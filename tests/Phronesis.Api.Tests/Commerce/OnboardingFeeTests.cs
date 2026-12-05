using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.Identity;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Commerce;

/// <summary>
/// The teacher onboarding fee and licence (P7.7): finance prices the fee; an approved teacher gets the invoice and
/// pays it like any other; finance confirming it makes them Active; only then can they buy a Teacher Arena licence.
/// </summary>
[Collection(nameof(SharedDatabase))]
public sealed class OnboardingFeeTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private const string Fee = "/api/v1/me/orders/onboarding-fee";
    private const string Fees = "/api/v1/admin/fees";
    private const string Application = "/api/v1/me/teacher-application";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Database
            .ExecuteSqlAsync($"UPDATE admin.feature_flags SET enabled = true WHERE key IN ('plans', 'teacher-applications')", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private async Task InDb(Func<PhronesisDbContext, Task> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<PhronesisDbContext>());
    }

    /// <summary>An approved teacher who accepted the agreement and owes only the fee.</summary>
    private async Task<(HttpClient Client, User User)> OnboardingTeacherAsync()
    {
        var (client, user) = await factory.SignInAsAsync(Roles.Teacher);
        await InDb(db =>
        {
            var now = DateTimeOffset.UtcNow;
            var profile = TeacherProfile.Start(user.Id);
            profile.UpdateDetails(new DateOnly(1985, 6, 20), 27, "0733444555", "Physics teacher", 14, null, [new("BEd", "Moi University", 2009)], DateOnly.FromDateTime(now.UtcDateTime));
            profile.SetCompetences([new(10, "physics")]);
            profile.MarkVerified();
            profile.AcceptAgreement(1, now).IsSuccess.ShouldBeTrue();
            var application = TeacherApplication.Start(user.Id, now);
            application.Submit(now);
            application.AssignTo(Guid.CreateVersion7(), now);
            application.Approve(Guid.CreateVersion7(), "Approved", now);
            db.AddRange(profile, application);
            profile.ClearDomainEvents();
            application.ClearDomainEvents();
            return db.SaveChangesAsync(Ct);
        });
        return (client, user);
    }

    private static async Task<Guid> PayAsync(HttpClient client, Guid order, decimal amount)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent("S" + Guid.NewGuid().ToString("N")[..9].ToUpperInvariant()), "code" },
            { new StringContent(amount.ToString(System.Globalization.CultureInfo.InvariantCulture)), "amount" },
            { new StringContent("0712345678"), "phone" },
            { new StringContent(DateTimeOffset.UtcNow.AddMinutes(-2).ToString("O")), "paidAt" },
        };
        var response = await client.PostAsync($"/api/v1/me/orders/{order}/payments", form, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await Body(response)).GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task A_teacher_pays_the_onboarding_fee_becomes_active_and_can_then_buy_a_licence()
    {
        await InDb(db => db.Database.ExecuteSqlAsync($"DELETE FROM commerce.fees", Ct));
        var (teacher, teacherUser) = await OnboardingTeacherAsync();
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);

        (await Body(await teacher.GetAsync(Application, Ct))).GetProperty("onboarding").GetProperty("fee").GetProperty("amount").ValueKind
            .ShouldBe(JsonValueKind.Null, "not priced yet");
        (await Code(await teacher.PostAsync(Fee, null, Ct))).ShouldBe("commerce.fee_not_set");

        (await finance.PutAsJsonAsync($"{Fees}/TeacherOnboarding", new { price = 1500.5m }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Body(await finance.PutAsJsonAsync($"{Fees}/TeacherOnboarding", new { price = 1500m }, Ct))).GetProperty("price").GetDecimal().ShouldBe(1500m);
        var listed = (await Body(await finance.GetAsync(Fees, Ct))).EnumerateArray().Single();
        (listed.GetProperty("kind").GetString(), listed.GetProperty("name").GetString()).ShouldBe(("TeacherOnboarding", "Teacher onboarding fee"));

        var order = await Body(await teacher.PostAsync(Fee, null, Ct));
        var orderId = order.GetProperty("id").GetGuid();
        (order.GetProperty("total").GetDecimal(), order.GetProperty("items")[0].GetProperty("type").GetString()).ShouldBe((1500m, "Fee"));
        order.GetProperty("forUserId").GetGuid().ShouldBe(teacherUser.Id);
        (await Body(await teacher.PostAsync(Fee, null, Ct))).GetProperty("id").GetGuid().ShouldBe(orderId, "asking again returns the open invoice");

        var steps = (await Body(await teacher.GetAsync(Application, Ct))).GetProperty("onboarding");
        (steps.GetProperty("fee").GetProperty("amount").GetDecimal(), steps.GetProperty("fee").GetProperty("orderId").GetGuid()).ShouldBe((1500m, orderId));

        var licence = (await Body(await finance.PostAsJsonAsync("/api/v1/admin/plans", new
        {
            code = $"t-{Guid.NewGuid():N}"[..20], audience = "Teacher", name = "Licence, monthly", description = (string?)null, price = 500m, duration = "P1M",
            entitlements = new object[] { new { key = "teacher.arena_access" } }, sortOrder = 0,
        }, Ct))).GetProperty("id").GetGuid();
        await finance.PostAsync($"/api/v1/admin/plans/{licence}/offer", null, Ct);
        (await Code(await teacher.PostAsJsonAsync("/api/v1/me/orders", new { planId = licence }, Ct))).ShouldBe("commerce.teacher_not_active");

        var payment = await PayAsync(teacher, orderId, 1500);
        (await finance.PostAsJsonAsync($"/api/v1/admin/payments/{payment}/confirm", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var after = await Body(await teacher.GetAsync(Application, Ct));
        after.GetProperty("teacherStatus").GetString().ShouldBe("Active", "the fee completes onboarding at once");
        after.GetProperty("onboarding").GetProperty("feePaid").GetBoolean().ShouldBeTrue();
        (!after.GetProperty("onboarding").TryGetProperty("fee", out var fee) || fee.ValueKind == JsonValueKind.Null).ShouldBeTrue("nothing left to pay");
        (await Code(await teacher.PostAsync(Fee, null, Ct))).ShouldBe("commerce.onboarding_fee_not_due");

        await factory.DispatchOutboxAsync();
        factory.Emails.To(teacherUser.Email).ShouldContain(m => m.Subject == "You're ready to teach on Phronesis");

        var licenceOrder = (await Body(await teacher.PostAsJsonAsync("/api/v1/me/orders", new { planId = licence }, Ct))).GetProperty("id").GetGuid();
        var licencePayment = await PayAsync(teacher, licenceOrder, 500);
        (await finance.PostAsJsonAsync($"/api/v1/admin/payments/{licencePayment}/confirm", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Body(await teacher.GetAsync("/api/v1/me/entitlements", Ct))).EnumerateArray()
            .ShouldContain(e => e.GetProperty("key").GetString() == "teacher.arena_access" && e.GetProperty("state").GetString() == "Active");
    }

    [Fact]
    public async Task Only_approved_teachers_who_owe_the_fee_can_get_its_invoice()
    {
        var (finance, _) = await factory.SignInAsAsync(Roles.FinanceAdmin);
        (await finance.PutAsJsonAsync($"{Fees}/TeacherOnboarding", new { price = 1500m }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var (learner, _) = await factory.SignInAsAsync(Roles.Learner);
        (await Code(await learner.PostAsync(Fee, null, Ct))).ShouldBe("commerce.onboarding_fee_not_due");
        var (applicant, _) = await factory.SignInAsAsync(Roles.Teacher);
        (await Code(await applicant.PostAsync(Fee, null, Ct))).ShouldBe("commerce.onboarding_fee_not_due", "not approved yet");
    }
}
