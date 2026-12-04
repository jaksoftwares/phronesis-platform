using Phronesis.Domain.Assessments;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Assessments;

public sealed class AssessmentTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    private static AssessmentSettings Settings(AssessmentKind kind, int? minutes = null, int? attempts = null, DateTimeOffset? opens = null, DateTimeOffset? closes = null, AnswerRelease release = AnswerRelease.AfterSubmit) =>
        AssessmentSettings.Create(kind, minutes, attempts, opens, closes, release, false, false).Value;

    [Fact]
    public void Each_kind_starts_with_its_defaults()
    {
        AssessmentSettings.DefaultFor(AssessmentKind.TopicalExercise).ShouldBe(new AssessmentSettings(null, null, null, null, AnswerRelease.AfterSubmit, false, true));
        var timed = AssessmentSettings.DefaultFor(AssessmentKind.TimedTest);
        (timed.TimeLimitMinutes, timed.MaxAttempts, timed.AnswerRelease).ShouldBe((40, 1, AnswerRelease.AfterClose));
    }

    [Fact]
    public void Settings_are_checked()
    {
        AssessmentSettings.Create(AssessmentKind.TimedTest, null, 1, null, null, AnswerRelease.AfterSubmit, false, false).Error.ShouldBeOfType<ValidationError>("a timed test needs a time limit");
        AssessmentSettings.Create(AssessmentKind.TopicalExercise, null, 11, null, null, AnswerRelease.AfterSubmit, false, false).Error.ShouldBeOfType<ValidationError>();
        AssessmentSettings.Create(AssessmentKind.MockExam, 120, 1, Now, Now.AddHours(-1), AnswerRelease.AfterSubmit, false, false).Error.ShouldBeOfType<ValidationError>();
        AssessmentSettings.Create(AssessmentKind.MockExam, 120, 1, null, null, AnswerRelease.AfterClose, false, false)
            .Error.ShouldBeOfType<ValidationError>("answers after closing need a closing time");
        AssessmentSettings.Create(AssessmentKind.MockExam, 120, 1, Now, Now.AddHours(3), AnswerRelease.AfterClose, false, false).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Questions_are_distinct_and_freezing_pins_them_with_their_marks()
    {
        var assessment = Assessment.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), AssessmentKind.TopicalExercise);
        var (a, b) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        assessment.SetQuestions([a, a]).Error.ShouldBeOfType<ValidationError>();
        assessment.Freeze([], Now).Error.ShouldBeOfType<ValidationError>("no questions yet");

        assessment.SetQuestions([a, b]).IsSuccess.ShouldBeTrue();
        assessment.Freeze([new(a, 1, 2), new(b, 3, 5)], Now).Value.ShouldBe(1);
        assessment.Versions.Single().TotalMarks.ShouldBe(7);
        assessment.Versions.Single().Items.ShouldBe([new AssessmentItem(a, 1, 2), new AssessmentItem(b, 3, 5)]);

        assessment.Freeze([new(b, 3, 5), new(a, 1, 2)], Now).IsFailure.ShouldBeTrue("the frozen order must match the assessment's");
    }

    [Fact]
    public void A_timed_test_cant_be_frozen_until_its_answers_have_a_release_time()
    {
        var assessment = Assessment.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), AssessmentKind.TimedTest);
        var question = Guid.CreateVersion7();
        assessment.SetQuestions([question]);

        assessment.Freeze([new(question, 1, 2)], Now).Error.ShouldBeOfType<ValidationError>();

        assessment.Configure(Settings(AssessmentKind.TimedTest, minutes: 30, attempts: 1, closes: Now.AddDays(7), release: AnswerRelease.AfterClose), "Answer every question.")
            .IsSuccess.ShouldBeTrue();
        assessment.Freeze([new(question, 1, 2)], Now).Value.ShouldBe(1);
        assessment.Versions.Single().Instructions.ShouldBe("Answer every question.");
    }
}
