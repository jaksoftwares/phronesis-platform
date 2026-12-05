using Phronesis.Domain.Common;
using Phronesis.Domain.People;

namespace Phronesis.Domain.Tests.People;

public sealed class TeacherApplicationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 1);
    private static readonly Guid Teacher = Guid.CreateVersion7();
    private static readonly Guid Reviewer = Guid.CreateVersion7();

    private static TeacherApplication UnderReview()
    {
        var app = TeacherApplication.Start(Teacher, Now);
        app.Submit(Now).IsSuccess.ShouldBeTrue();
        app.StartReview(Reviewer, Now).IsSuccess.ShouldBeTrue();
        return app;
    }

    [Fact]
    public void A_new_application_is_an_editable_draft_with_its_start_in_the_history()
    {
        var app = TeacherApplication.Start(Teacher, Now);

        app.Status.ShouldBe(ApplicationStatus.Draft);
        app.IsEditable.ShouldBeTrue();
        app.History.ShouldHaveSingleItem().ActorUserId.ShouldBe(Teacher);
    }

    [Fact]
    public void Changes_requested_then_resubmitted_then_interview_then_approval()
    {
        var app = UnderReview();
        app.IsEditable.ShouldBeFalse();

        app.RequestChanges(Reviewer, "  Upload a clearer copy of your ID.  ", Now).IsSuccess.ShouldBeTrue();
        app.IsEditable.ShouldBeTrue();
        app.Submit(Now.AddDays(1)).IsSuccess.ShouldBeTrue();
        app.Submissions.ShouldBe(2);
        app.SubmittedAt.ShouldBe(Now.AddDays(1));

        app.StartReview(Reviewer, Now).IsSuccess.ShouldBeTrue();
        app.ScheduleInterview(Reviewer, Now.AddDays(2), "https://meet.google.com/abc-defg-hij", Now).IsSuccess.ShouldBeTrue();
        app.Approve(Reviewer, "Strong in Mathematics; good interview.", Now.AddDays(3)).IsSuccess.ShouldBeTrue();

        app.IsDecided.ShouldBeTrue();
        app.DecidedAt.ShouldBe(Now.AddDays(3));
        app.History.Select(h => h.Status).ShouldBe([
            ApplicationStatus.Draft, ApplicationStatus.Submitted, ApplicationStatus.UnderReview, ApplicationStatus.ChangesRequested,
            ApplicationStatus.Submitted, ApplicationStatus.UnderReview, ApplicationStatus.InterviewScheduled, ApplicationStatus.Approved,
        ]);
        app.History[3].Note.ShouldBe("Upload a clearer copy of your ID.");
        app.DomainEvents.OfType<TeacherApplicationStatusChanged>().Count().ShouldBe(7);
    }

    [Fact]
    public void Moves_out_of_order_are_refused()
    {
        var draft = TeacherApplication.Start(Teacher, Now);
        draft.StartReview(Reviewer, Now).Error.ShouldBe(ApplicationErrors.WrongStatus);
        draft.Approve(Reviewer, "Looks fine", Now).Error.ShouldBe(ApplicationErrors.WrongStatus);

        var app = UnderReview();
        app.Submit(Now).Error.ShouldBe(ApplicationErrors.WrongStatus, "already with the reviewers");
        app.Reject(Reviewer, "Qualifications could not be confirmed.", Now).IsSuccess.ShouldBeTrue();
        app.RequestChanges(Reviewer, "More documents", Now).Error.ShouldBe(ApplicationErrors.WrongStatus, "a decision is final");
    }

    [Fact]
    public void Changes_and_decisions_need_a_reason()
    {
        var app = UnderReview();

        app.RequestChanges(Reviewer, " ", Now).Error.ShouldBeOfType<ValidationError>();
        app.Reject(Reviewer, string.Empty, Now).Error.ShouldBeOfType<ValidationError>();
        app.Status.ShouldBe(ApplicationStatus.UnderReview);
    }

    [Fact]
    public void A_teacher_must_be_an_adult_with_a_kenyan_mobile_and_a_qualification()
    {
        var profile = TeacherProfile.Start(Teacher);
        profile.Status.ShouldBe(TeacherStatus.Applicant);
        profile.HasDetails.ShouldBeFalse();

        var refused = profile.UpdateDetails(Today.AddYears(-17), 47, "12345", "Bio", 3, "12a", [], Today);
        var errors = refused.Error.ShouldBeOfType<ValidationError>().Errors;
        errors.Keys.ShouldBe(["dateOfBirth", "phoneNumber", "tscNumber", "qualifications"], ignoreOrder: true);

        profile.UpdateDetails(
            new DateOnly(1990, 5, 2), 47, "0712 345 678", " I teach maths. ", 8, " 123 456 ",
            [new TeacherQualification(" BEd (Science) ", "Kenyatta University", 2013)], Today).IsSuccess.ShouldBeTrue();

        profile.HasDetails.ShouldBeTrue();
        profile.PhoneNumber.ShouldBe("+254712345678");
        profile.TscNumber.ShouldBe("123456");
        profile.Bio.ShouldBe("I teach maths.");
        profile.Qualifications.ShouldHaveSingleItem().Title.ShouldBe("BEd (Science)");
    }

    [Fact]
    public void Competences_are_kept_once_each_in_grade_order()
    {
        var profile = TeacherProfile.Start(Teacher);
        profile.SetCompetences([new(9, "mathematics"), new(7, "mathematics"), new(9, "mathematics"), new(7, "english")]);

        profile.Competences.ShouldBe([new(7, "english"), new(7, "mathematics"), new(9, "mathematics")]);
        profile.HasCompetences.ShouldBeTrue();
    }
}

public sealed class TeacherDocumentTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static TeacherDocument Doc() =>
        TeacherDocument.Upload(Guid.CreateVersion7(), Guid.CreateVersion7(), TeacherDocumentType.NationalId, "verification/2026/12/x.pdf",
            "application/pdf", 1200, new string('a', 64), "id.pdf", Now);

    [Fact]
    public void Not_accepting_a_document_needs_a_reason_and_a_verdict_is_given_once()
    {
        var doc = Doc();
        doc.Review(Guid.CreateVersion7(), accepted: false, " ", Now).Error.ShouldBeOfType<ValidationError>();
        doc.Review(Guid.CreateVersion7(), accepted: false, "The photo is unreadable.", Now).IsSuccess.ShouldBeTrue();

        doc.Status.ShouldBe(TeacherDocumentStatus.Rejected);
        doc.CountsTowardsRequirements.ShouldBeFalse();
        doc.Review(Guid.CreateVersion7(), accepted: true, null, Now).Error.ShouldBe(TeacherDocumentErrors.AlreadyReviewed);
    }

    [Fact]
    public void An_accepted_document_cannot_be_removed_but_others_can_and_their_file_goes_too()
    {
        var accepted = Doc();
        accepted.Review(Guid.CreateVersion7(), accepted: true, null, Now);
        accepted.Remove(Now).Error.ShouldBe(TeacherDocumentErrors.Locked);

        var pending = Doc();
        pending.Remove(Now).IsSuccess.ShouldBeTrue();
        pending.DomainEvents.OfType<TeacherDocumentRemoved>().ShouldHaveSingleItem().StorageKey.ShouldBe("verification/2026/12/x.pdf");
    }

    [Fact]
    public void A_tsc_certificate_is_required_only_when_a_tsc_number_is_given()
    {
        var today = new DateOnly(2026, 12, 1);
        var profile = TeacherProfile.Start(Guid.CreateVersion7());
        profile.UpdateDetails(new DateOnly(1990, 1, 1), 47, "0712345678", "Bio", 3, null, [new("BEd", "KU", 2015)], today);
        TeacherDocumentRequirements.For(profile).ShouldNotContain(TeacherDocumentType.TscCertificate);

        profile.UpdateDetails(new DateOnly(1990, 1, 1), 47, "0712345678", "Bio", 3, "123456", [new("BEd", "KU", 2015)], today);
        TeacherDocumentRequirements.For(profile).ShouldBe([
            TeacherDocumentType.NationalId, TeacherDocumentType.Certificate, TeacherDocumentType.TscCertificate, TeacherDocumentType.GoodConduct,
        ]);
    }
}

public sealed class TeacherReviewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid Teacher = Guid.CreateVersion7();
    private static readonly Guid Reviewer = Guid.CreateVersion7();

    private static TeacherApplication Submitted()
    {
        var app = TeacherApplication.Start(Teacher, Now);
        app.Submit(Now);
        return app;
    }

    [Fact]
    public void Taking_a_submitted_application_starts_the_review_and_another_reviewer_can_take_it_over()
    {
        var app = Submitted();
        app.AssignTo(Teacher, Now).Error.ShouldBe(ApplicationErrors.OwnApplication);

        app.AssignTo(Reviewer, Now).IsSuccess.ShouldBeTrue();
        app.Status.ShouldBe(ApplicationStatus.UnderReview);
        app.AssignedReviewerId.ShouldBe(Reviewer);

        var other = Guid.CreateVersion7();
        app.AssignTo(other, Now).IsSuccess.ShouldBeTrue();
        app.AssignedReviewerId.ShouldBe(other);
        app.Status.ShouldBe(ApplicationStatus.UnderReview);
        app.DomainEvents.OfType<TeacherApplicationAssigned>().Count().ShouldBe(2);
    }

    [Fact]
    public void An_interview_needs_a_meet_link_and_a_future_time_and_can_be_moved()
    {
        var app = Submitted();
        app.AssignTo(Reviewer, Now);

        app.ScheduleInterview(Reviewer, Now.AddDays(1), "https://zoom.us/j/123", Now).Error.ShouldBe(ApplicationErrors.InterviewInvalid);
        app.ScheduleInterview(Reviewer, Now.AddHours(-1), "https://meet.google.com/abc-defg-hij", Now).Error.ShouldBe(ApplicationErrors.InterviewInPast);

        app.ScheduleInterview(Reviewer, Now.AddDays(1), " https://meet.google.com/abc-defg-hij ", Now).IsSuccess.ShouldBeTrue();
        app.Status.ShouldBe(ApplicationStatus.InterviewScheduled);
        app.ScheduleInterview(Reviewer, Now.AddDays(2), "https://meet.google.com/xyz-abcd-efg", Now).IsSuccess.ShouldBeTrue();

        app.InterviewAt.ShouldBe(Now.AddDays(2));
        app.InterviewAt!.Value.Offset.ShouldBe(TimeSpan.Zero);

        var inKenya = new DateTimeOffset(2026, 12, 5, 10, 30, 0, TimeSpan.FromHours(3));
        app.ScheduleInterview(Reviewer, inKenya, "https://meet.google.com/xyz-abcd-efg", Now).IsSuccess.ShouldBeTrue();
        app.InterviewAt.ShouldBe(inKenya);
        app.InterviewAt!.Value.Offset.ShouldBe(TimeSpan.Zero, "stored as UTC");
        app.MeetLink.ShouldBe("https://meet.google.com/xyz-abcd-efg");
        app.History.Count(h => h.Status == ApplicationStatus.InterviewScheduled).ShouldBe(1, "moving it is not a new step");
        app.DomainEvents.OfType<TeacherInterviewScheduled>().Select(e => e.Rescheduled).ShouldBe([false, true, true]);
    }

    [Fact]
    public void The_checklist_keeps_each_item_once_and_skips_tsc_without_a_tsc_number()
    {
        var app = Submitted();
        app.SetChecks([ReviewCheck.GoodConductConfirmed, ReviewCheck.IdentityConfirmed, ReviewCheck.IdentityConfirmed]);
        app.Checks.ShouldBe(new HashSet<ReviewCheck> { ReviewCheck.IdentityConfirmed, ReviewCheck.GoodConductConfirmed });

        var profile = TeacherProfile.Start(Teacher);
        TeacherApplication.ChecksFor(profile).ShouldNotContain(ReviewCheck.TscConfirmed);
        app.AddNote(Reviewer, "  ", Now).Error.ShouldBe(ApplicationErrors.NoteEmpty);
        app.AddNote(Reviewer, "Called the referee; positive.", Now).IsSuccess.ShouldBeTrue();
        app.Notes.ShouldHaveSingleItem().AuthorUserId.ShouldBe(Reviewer);
    }
}

public sealed class TeacherStandingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid Admin = Guid.CreateVersion7();

    private static TeacherProfile Verified()
    {
        var profile = TeacherProfile.Start(Guid.CreateVersion7());
        profile.MarkVerified();
        return profile;
    }

    [Fact]
    public void A_teacher_becomes_active_only_with_both_the_agreement_and_the_fee_in_either_order()
    {
        TeacherProfile.Start(Guid.CreateVersion7()).AcceptAgreement(1, Now).Error.ShouldBe(TeacherStandingErrors.NotAwaitingAgreement);

        var agreementFirst = Verified();
        agreementFirst.AcceptAgreement(1, Now).IsSuccess.ShouldBeTrue();
        agreementFirst.Status.ShouldBe(TeacherStatus.Onboarding);
        agreementFirst.CanTeach.ShouldBeFalse();
        agreementFirst.RecordOnboardingFee(Now);
        agreementFirst.Status.ShouldBe(TeacherStatus.Active);
        agreementFirst.CanTeach.ShouldBeTrue();

        var feeFirst = Verified();
        feeFirst.RecordOnboardingFee(Now);
        feeFirst.Status.ShouldBe(TeacherStatus.Verified);
        feeFirst.AcceptAgreement(2, Now);
        feeFirst.Status.ShouldBe(TeacherStatus.Active);
        feeFirst.AgreementVersion.ShouldBe(2);
    }

    [Fact]
    public void Suspension_needs_a_reason_and_reinstating_returns_the_teacher_where_they_were()
    {
        var teacher = Verified();
        teacher.AcceptAgreement(1, Now);

        teacher.Suspend(Admin, " ", Now).Error.ShouldBeOfType<ValidationError>();
        teacher.Suspend(Admin, "Complaint under investigation.", Now).IsSuccess.ShouldBeTrue();
        teacher.IsBlocked.ShouldBeTrue();
        teacher.Suspend(Admin, "Again", Now).Error.ShouldBe(TeacherStandingErrors.CannotSuspend);

        teacher.Reinstate(Admin, "Investigation closed; no concerns.", Now).IsSuccess.ShouldBeTrue();
        teacher.Status.ShouldBe(TeacherStatus.Onboarding);
        teacher.StandingReason.ShouldBe("Investigation closed; no concerns.");
        teacher.DomainEvents.OfType<TeacherStandingChanged>().Select(e => e.To).ShouldBe([TeacherStatus.Suspended, TeacherStatus.Onboarding]);
    }

    [Fact]
    public void A_fee_confirmed_during_a_suspension_activates_the_teacher_when_reinstated()
    {
        var teacher = Verified();
        teacher.AcceptAgreement(1, Now);
        teacher.Suspend(Admin, "Complaint under investigation.", Now);
        teacher.RecordOnboardingFee(Now);
        teacher.Status.ShouldBe(TeacherStatus.Suspended);

        teacher.Reinstate(Admin, "No concerns.", Now).IsSuccess.ShouldBeTrue();
        teacher.Status.ShouldBe(TeacherStatus.Active);
        teacher.DomainEvents.OfType<TeacherStandingChanged>().Select(e => e.To)
            .ShouldBe([TeacherStatus.Suspended, TeacherStatus.Onboarding, TeacherStatus.Active]);
    }

    [Fact]
    public void Revocation_is_final()
    {
        TeacherProfile.Start(Guid.CreateVersion7()).Revoke(Admin, "No", Now).Error.ShouldBe(TeacherStandingErrors.CannotRevoke);

        var teacher = Verified();
        teacher.Suspend(Admin, "Investigating", Now);
        teacher.Revoke(Admin, "Safeguarding breach confirmed.", Now).IsSuccess.ShouldBeTrue();

        teacher.Status.ShouldBe(TeacherStatus.Revoked);
        teacher.Reinstate(Admin, "Mistake", Now).Error.ShouldBe(TeacherStandingErrors.NotSuspended);
        teacher.Revoke(Admin, "Again", Now).Error.ShouldBe(TeacherStandingErrors.CannotRevoke);
        teacher.RecordOnboardingFee(Now);
        teacher.CanTeach.ShouldBeFalse();
    }
}
