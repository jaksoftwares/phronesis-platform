using Phronesis.Domain.Common;
using Phronesis.Domain.Compliance;
using Phronesis.Domain.Identity;

namespace Phronesis.Domain.Tests.Compliance;

public sealed class LegalDocumentTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid Owner = Guid.CreateVersion7();

    private static LegalDocument First() =>
        LegalDocument.Publish(LegalDocumentKind.Terms, null, " Terms of use ", " Body ", null, Owner, Now).Value;

    [Fact]
    public void The_first_version_is_one_and_needs_no_change_summary()
    {
        var document = First();

        (document.Version, document.Title, document.Body, document.ChangeSummary).ShouldBe((1, "Terms of use", "Body", (string?)null));
        document.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<LegalDocumentPublished>().Version.ShouldBe(1);
    }

    [Fact]
    public void Later_versions_count_up_and_must_explain_the_change()
    {
        var first = First();

        LegalDocument.Publish(LegalDocumentKind.Terms, first, "Terms of use", "New body", null, Owner, Now)
            .Error.ShouldBeOfType<ValidationError>().Errors.Keys.ShouldBe(["changeSummary"]);
        LegalDocument.Publish(LegalDocumentKind.Terms, first, "Terms of use", "New body", "Clarified refunds.", Owner, Now)
            .Value.Version.ShouldBe(2);
    }

    [Fact]
    public void An_identical_text_is_not_a_new_version() =>
        LegalDocument.Publish(LegalDocumentKind.Terms, First(), "Terms of use", "Body", "No change.", Owner, Now)
            .Error.ShouldBeOfType<ValidationError>().Errors["body"].ShouldBe(["This is the same as the current version."]);

    [Fact]
    public void Title_and_body_are_required() =>
        LegalDocument.Publish(LegalDocumentKind.Privacy, null, "", "  ", null, Owner, Now)
            .Error.ShouldBeOfType<ValidationError>().Errors.Keys.Order().ShouldBe(["body", "title"]);

    [Fact]
    public void A_version_must_follow_its_own_kind() =>
        Should.Throw<ArgumentException>(() => LegalDocument.Publish(LegalDocumentKind.Privacy, First(), "P", "B", "x", Owner, Now));

    [Fact]
    public void Acceptance_records_the_exact_version()
    {
        var acceptance = AgreementAcceptance.Record(Guid.CreateVersion7(), First(), Now, "203.0.113.7", "Firefox");

        (acceptance.Kind, acceptance.Version, acceptance.AcceptedAt).ShouldBe((LegalDocumentKind.Terms, 1, Now));
    }
}

public sealed class VerificationTokenTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    private static VerificationToken NewToken() =>
        VerificationToken.Issue(Guid.CreateVersion7(), TokenPurpose.EmailVerification, new string('a', 64), Now, VerificationPolicy.EmailVerificationLifetime);

    [Fact]
    public void A_token_works_once()
    {
        var token = NewToken();

        token.Consume(Now.AddMinutes(5)).ShouldBeTrue();
        token.Consume(Now.AddMinutes(6)).ShouldBeFalse();
        token.ConsumedAt.ShouldBe(Now.AddMinutes(5));
    }

    [Fact]
    public void A_token_expires_after_its_lifetime()
    {
        var token = NewToken();

        token.IsUsable(Now.AddHours(23)).ShouldBeTrue();
        token.Consume(Now.AddHours(24)).ShouldBeFalse();
    }

    [Fact]
    public void Only_pending_accounts_get_verification_emails()
    {
        var user = User.Create("a@example.co.ke", "A", Now).Value;
        user.ClearDomainEvents();

        user.RequestVerificationEmail(Now).ShouldBeTrue();
        user.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<VerificationEmailRequested>();
        user.VerifyEmail(Now);
        user.RequestVerificationEmail(Now).ShouldBeFalse();
    }
}
