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
        app.ScheduleInterview(Reviewer, Now).IsSuccess.ShouldBeTrue();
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
