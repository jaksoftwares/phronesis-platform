using Phronesis.Domain.Assessments;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Assessments;

public sealed class AttemptTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid Learner = Guid.CreateVersion7();

    private static QuestionVersion Question(QuestionInput input) => Domain.Assessments.Question.Create(Guid.CreateVersion7(), QuestionRules.Draft(input).Value, Now).Current;

    private sealed record Setup(AssessmentVersion Version, Dictionary<Guid, QuestionVersion> Questions, Guid TrueFalse, Guid Essay);

    /// <summary>A true/false question worth 2 and an essay worth 5, frozen with the given settings.</summary>
    private static Setup Frozen(AssessmentSettings settings, AssessmentKind kind = AssessmentKind.TopicalExercise)
    {
        var trueFalse = Question(new QuestionInput(QuestionType.TrueFalse, "The sun is a star.", 2, Difficulty.Easy, null, null, TrueAnswer: true));
        var essay = Question(new QuestionInput(QuestionType.LongAnswer, "Explain why.", 5, Difficulty.Hard, null, "Mentions fusion and light."));
        var (tf, es) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var assessment = Assessment.Create(Guid.CreateVersion7(), Guid.CreateVersion7(), kind);
        assessment.Configure(settings, null);
        assessment.SetQuestions([tf, es]);
        assessment.Freeze([new(tf, 1, 2), new(es, 1, 5)], Now);
        return new Setup(assessment.Versions.Single(), new Dictionary<Guid, QuestionVersion> { [tf] = trueFalse, [es] = essay }, tf, es);
    }

    private static readonly AssessmentSettings Practice = AssessmentSettings.DefaultFor(AssessmentKind.TopicalExercise);

    private static Attempt Start(Setup s, DateTimeOffset? at = null) =>
        Attempt.Start(Guid.CreateVersion7(), s.Version.AssessmentId, s.Version, s.Questions, Learner, 1, at ?? Now, new Random(7));

    [Fact]
    public void The_deadline_is_the_time_limit_cut_short_by_the_closing_time()
    {
        Start(Frozen(Practice)).Deadline.ShouldBeNull("untimed practice with no closing time");

        var timed = AssessmentSettings.Create(AssessmentKind.TimedTest, 30, 1, null, null, AnswerRelease.AfterSubmit, false, false).Value;
        Start(Frozen(timed, AssessmentKind.TimedTest)).Deadline.ShouldBe(Now.AddMinutes(30));

        var closingSoon = AssessmentSettings.Create(AssessmentKind.TimedTest, 30, 1, null, Now.AddMinutes(10), AnswerRelease.AfterSubmit, false, false).Value;
        Start(Frozen(closingSoon, AssessmentKind.TimedTest)).Deadline.ShouldBe(Now.AddMinutes(10));
    }

    [Fact]
    public void Answers_are_refused_after_the_deadline_and_its_grace()
    {
        var timed = AssessmentSettings.Create(AssessmentKind.TimedTest, 30, 1, null, null, AnswerRelease.AfterSubmit, false, false).Value;
        var s = Frozen(timed, AssessmentKind.TimedTest);
        var attempt = Start(s);

        attempt.SaveAnswer(s.TrueFalse, new QuestionResponse(TrueFalse: true), Now.AddMinutes(30).AddSeconds(20)).IsSuccess.ShouldBeTrue("within the grace");
        attempt.SaveAnswer(s.TrueFalse, new QuestionResponse(TrueFalse: false), Now.AddMinutes(31)).Error.ShouldBe(AttemptErrors.TimeUp);
        attempt.SaveAnswer(Guid.CreateVersion7(), new QuestionResponse(TrueFalse: true), Now).Error.ShouldBeOfType<ValidationError>();
        attempt.Answers.Single().Response.TrueFalse.ShouldBe(true, "the refused save changed nothing");
    }

    [Fact]
    public void Submitting_marks_objective_answers_and_a_person_completes_the_rest()
    {
        var s = Frozen(Practice);
        var attempt = Start(s);
        attempt.SaveAnswer(s.TrueFalse, new QuestionResponse(TrueFalse: true), Now);
        attempt.SaveAnswer(s.Essay, new QuestionResponse(Text: "Fusion in its core gives off light."), Now);

        attempt.Submit(s.Version, s.Questions, Now).IsSuccess.ShouldBeTrue();
        attempt.Status.ShouldBe(AttemptStatus.AwaitingGrading);
        attempt.Results.Single(r => r.QuestionId == s.TrueFalse).Score.ShouldBe(2);
        attempt.Score.ShouldBeNull("not complete until the essay is graded");

        attempt.Grade(s.Essay, 4.5m, "Good, mention gravity too.", Learner, Now).Error.ShouldBe(AttemptErrors.OwnAttempt);
        attempt.Grade(s.Essay, 4.3m, null, Guid.CreateVersion7(), Now).Error.ShouldBeOfType<ValidationError>("half marks only");
        attempt.Grade(s.Essay, 6, null, Guid.CreateVersion7(), Now).Error.ShouldBeOfType<ValidationError>();
        attempt.Grade(s.TrueFalse, 1, null, Guid.CreateVersion7(), Now).Error.ShouldBe(AttemptErrors.NothingToGrade, "marked automatically");

        attempt.Grade(s.Essay, 4.5m, "Good, mention gravity too.", Guid.CreateVersion7(), Now).IsSuccess.ShouldBeTrue();
        attempt.Status.ShouldBe(AttemptStatus.Completed);
        attempt.Score.ShouldBe(6.5m);
        attempt.DomainEvents.OfType<AttemptCompleted>().Single().TotalMarks.ShouldBe(7);
        attempt.Submit(s.Version, s.Questions, Now).Error.ShouldBe(AttemptErrors.NotInProgress);
    }

    [Fact]
    public void A_blank_written_answer_scores_zero_without_waiting_for_a_grader()
    {
        var s = Frozen(Practice);
        var attempt = Start(s);
        attempt.SaveAnswer(s.TrueFalse, new QuestionResponse(TrueFalse: false), Now);

        attempt.Submit(s.Version, s.Questions, Now, automatically: true).IsSuccess.ShouldBeTrue();

        attempt.Status.ShouldBe(AttemptStatus.Completed);
        (attempt.Score, attempt.SubmittedAutomatically).ShouldBe((0m, true));
    }

    [Fact]
    public void Shuffled_layouts_are_fixed_at_the_start()
    {
        var settings = AssessmentSettings.Create(AssessmentKind.TopicalExercise, null, null, null, null, AnswerRelease.AfterSubmit, true, true).Value;
        var s = Frozen(settings);
        var attempt = Start(s);

        attempt.Layout.Select(l => l.QuestionId).ShouldBe([s.TrueFalse, s.Essay], ignoreOrder: true);
        attempt.Layout.ShouldAllBe(l => l.Order == null, "true/false and essays have nothing to shuffle");
    }
}
