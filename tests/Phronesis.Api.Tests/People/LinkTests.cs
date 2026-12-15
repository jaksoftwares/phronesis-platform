using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Identity;
using Phronesis.Domain.Notifications;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.People;

/// <summary>Learner–guardian links, consent and the under-18 rules (D-020).</summary>
[Collection(nameof(SharedDatabase))]
public sealed class LinkTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<JsonElement> Body(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<string> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("code").GetString()!;

    private async Task<(HttpClient Client, User User)> Learner(string born = "2012-03-14")
    {
        var (client, user) = await factory.SignInAsAsync(Roles.Learner);
        (await client.PutAsJsonAsync("/api/v1/me/learner-profile", new { dateOfBirth = born, grade = 8, countyCode = 22, subjects = new[] { "english" } }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        return (client, user);
    }

    private async Task<(HttpClient Client, User User)> Guardian()
    {
        var (client, user) = await factory.SignInAsAsync(Roles.Guardian);
        (await client.PutAsJsonAsync("/api/v1/me/guardian-profile", new { countyCode = 22, phoneNumber = "0722000111" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return (client, user);
    }

    private async Task<string> InvitationToken(string to)
    {
        await factory.DispatchOutboxAsync();
        // The latest invitation, not just the latest email: a "now linked" notice can be sent in the same outbox pass.
        var link = factory.Emails.To(to).Select(CapturedEmails.LinkIn).Last(l => l.AbsolutePath == "/accept-link");
        return Uri.UnescapeDataString(link.Query.Split('=', 2)[1]);
    }

    private static Task<HttpResponseMessage> Accept(HttpClient client, string token, string? relationship = null, bool primary = false, bool consent = false) =>
        client.PostAsJsonAsync("/api/v1/links/accept", new { token, relationship, isPrimaryPayer = primary, consent }, Ct);

    private static async Task<bool> NeedsConsent(HttpClient learner) =>
        (await learner.GetFromJsonAsync<JsonElement>("/api/v1/me/learner-profile", Ct)).GetProperty("needsGuardianConsent").GetBoolean();

    [Fact]
    public async Task A_guardian_invites_a_learner_with_consent_and_the_learner_accepts()
    {
        var (mum, mumUser) = await Guardian();
        var (child, childUser) = await Learner();
        (await NeedsConsent(child)).ShouldBeTrue("under 18 with no consenting guardian");

        var invited = await mum.PostAsJsonAsync("/api/v1/me/linked-learners/invitations",
            new { email = childUser.Email.ToUpperInvariant(), relationship = "Mother", isPrimaryPayer = true, consent = true }, Ct);
        invited.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var token = await InvitationToken(childUser.Email);
        factory.Emails.To(childUser.Email)[^1].Subject.ShouldContain("wants to link to your Phronesis account");

        var preview = await Body(await child.PostAsJsonAsync("/api/v1/links/preview", new { token }, Ct));
        preview.GetProperty("forThisAccount").GetBoolean().ShouldBeTrue();
        preview.GetProperty("initiator").GetString().ShouldBe("Guardian");

        (await Accept(child, token)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await NeedsConsent(child)).ShouldBeFalse();
        (await Accept(child, token)).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity, "invitations work once");

        var learners = await mum.GetFromJsonAsync<JsonElement[]>("/api/v1/me/linked-learners", Ct);
        var linked = learners!.ShouldHaveSingleItem();
        linked.GetProperty("status").GetString().ShouldBe("Active");
        linked.GetProperty("admissionNumber").GetString()!.ShouldMatch(@"^PH\d{2}-\d{6}$");
        linked.GetProperty("isMinor").GetBoolean().ShouldBeTrue();
        linked.GetProperty("isPrimaryPayer").GetBoolean().ShouldBeTrue();

        await factory.DispatchOutboxAsync();
        factory.Emails.To(mumUser.Email).ShouldContain(m => m.Subject.StartsWith("You're now linked to", StringComparison.Ordinal));

        // Both sides also have it in their inbox (P9.1), once each however often the event is retried.
        await factory.DispatchOutboxAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var inbox = await scope.ServiceProvider.GetRequiredService<PhronesisDbContext>().Set<Notification>()
            .Where(n => (n.UserId == mumUser.Id || n.UserId == childUser.Id) && n.Event == "family.link_started").ToListAsync(Ct);
        inbox.Count.ShouldBe(2);
        inbox.ShouldAllBe(n => n.Topic == NotificationTopic.Family && n.Email == EmailDelivery.Sent);
    }

    [Fact]
    public async Task A_learner_invites_a_guardian_who_must_give_consent_and_relationship()
    {
        var (child, _) = await Learner();
        var (dad, dadUser) = await Guardian();

        (await child.PostAsJsonAsync("/api/v1/me/guardians/invitations", new { email = dadUser.Email }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var token = await InvitationToken(dadUser.Email);

        (await Code(await Accept(dad, token, "Father"))).ShouldBe("common.validation_failed");
        (await Code(await Accept(dad, token, consent: true))).ShouldBe("common.validation_failed");
        (await Accept(dad, token, "Father", consent: true)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var guardians = await child.GetFromJsonAsync<JsonElement[]>("/api/v1/me/guardians", Ct);
        var g = guardians!.ShouldHaveSingleItem();
        g.GetProperty("relationship").GetString().ShouldBe("Father");
        g.GetProperty("consentGivenAt").ValueKind.ShouldBe(JsonValueKind.String);
        (await NeedsConsent(child)).ShouldBeFalse();
    }

    [Fact]
    public async Task Only_the_invited_address_and_the_right_kind_of_account_can_accept()
    {
        var (child, _) = await Learner();
        var (stranger, _) = await Guardian();
        var (otherLearner, _) = await Learner();
        var invitedEmail = $"guardian-{Guid.NewGuid():N}@example.co.ke";

        (await child.PostAsJsonAsync("/api/v1/me/guardians/invitations", new { email = invitedEmail }, Ct)).StatusCode
            .ShouldBe(HttpStatusCode.Accepted, "the same answer whether or not the address has an account");
        var token = await InvitationToken(invitedEmail);

        (await Body(await stranger.PostAsJsonAsync("/api/v1/links/preview", new { token }, Ct))).GetProperty("forThisAccount").GetBoolean().ShouldBeFalse();
        (await Code(await Accept(stranger, token, "Father", consent: true))).ShouldBe("people.link_wrong_account");
        (await Code(await Accept(otherLearner, token))).ShouldBe("people.link_wrong_account");
    }

    [Fact]
    public async Task Under_18_a_learner_cannot_hide_things_from_or_remove_a_guardian_but_an_adult_can()
    {
        var (minor, minorUser) = await Learner();
        var (guardian, _) = await Guardian();
        await guardian.PostAsJsonAsync("/api/v1/me/linked-learners/invitations", new { email = minorUser.Email, relationship = "Guardian", isPrimaryPayer = false, consent = true }, Ct);
        (await Accept(minor, await InvitationToken(minorUser.Email))).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var linkId = (await minor.GetFromJsonAsync<JsonElement[]>("/api/v1/me/guardians", Ct))![0].GetProperty("linkId").GetGuid();

        (await Code(await minor.PutAsJsonAsync($"/api/v1/me/guardians/{linkId}/visibility", new { progress = true, attendance = true, payments = false }, Ct)))
            .ShouldBe("people.minor_visibility_fixed");
        (await Code(await minor.DeleteAsync($"/api/v1/me/guardians/{linkId}", Ct))).ShouldBe("people.minor_cannot_end_link");

        var (adult, adultUser) = await Learner(born: "2000-01-01");
        (await NeedsConsent(adult)).ShouldBeFalse("adults need no guardian");
        await guardian.PostAsJsonAsync("/api/v1/me/linked-learners/invitations", new { email = adultUser.Email, relationship = "Mother", isPrimaryPayer = false, consent = true }, Ct);
        (await Accept(adult, await InvitationToken(adultUser.Email))).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var adultLink = (await adult.GetFromJsonAsync<JsonElement[]>("/api/v1/me/guardians", Ct))![0].GetProperty("linkId").GetGuid();
        (await adult.PutAsJsonAsync($"/api/v1/me/guardians/{adultLink}/visibility", new { progress = true, attendance = false, payments = false }, Ct)).StatusCode
            .ShouldBe(HttpStatusCode.NoContent);
        (await adult.DeleteAsync($"/api/v1/me/guardians/{adultLink}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_learner_has_at_most_one_primary_payer()
    {
        var (child, childUser) = await Learner();
        var (mum, _) = await Guardian();
        var (dad, _) = await Guardian();
        foreach (var (g, rel) in new[] { (mum, "Mother"), (dad, "Father") })
        {
            await g.PostAsJsonAsync("/api/v1/me/linked-learners/invitations", new { email = childUser.Email, relationship = rel, isPrimaryPayer = true, consent = true }, Ct);
            (await Accept(child, await InvitationToken(childUser.Email))).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        var primaries = (await child.GetFromJsonAsync<JsonElement[]>("/api/v1/me/guardians", Ct))!.Count(g => g.GetProperty("isPrimaryPayer").GetBoolean());
        primaries.ShouldBe(1);
        (await mum.GetFromJsonAsync<JsonElement[]>("/api/v1/me/linked-learners", Ct))![0].GetProperty("isPrimaryPayer").GetBoolean()
            .ShouldBeFalse("the later choice wins");
    }

    [Fact]
    public async Task Ending_a_link_tells_both_sides()
    {
        var (child, childUser) = await Learner();
        var (mum, mumUser) = await Guardian();
        await mum.PostAsJsonAsync("/api/v1/me/linked-learners/invitations", new { email = childUser.Email, relationship = "Mother", isPrimaryPayer = false, consent = true }, Ct);
        await Accept(child, await InvitationToken(childUser.Email));
        var linkId = (await mum.GetFromJsonAsync<JsonElement[]>("/api/v1/me/linked-learners", Ct))![0].GetProperty("linkId").GetGuid();

        (await mum.DeleteAsync($"/api/v1/me/linked-learners/{linkId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await mum.GetFromJsonAsync<JsonElement[]>("/api/v1/me/linked-learners", Ct))!.ShouldBeEmpty();
        (await NeedsConsent(child)).ShouldBeTrue();
        await factory.DispatchOutboxAsync();
        factory.Emails.To(mumUser.Email).ShouldContain(m => m.Subject.StartsWith("You're no longer linked to", StringComparison.Ordinal));
        factory.Emails.To(childUser.Email).ShouldContain(m => m.Subject.EndsWith("is no longer linked to you", StringComparison.Ordinal));
        (await factory.Services.CreateAsyncScope().ServiceProvider.GetRequiredService<PhronesisDbContext>()
            .Set<GuardianLink>().SingleAsync(l => l.Id == linkId, Ct)).Status.ShouldBe(LinkStatus.Ended, "kept for the record");
    }
}
