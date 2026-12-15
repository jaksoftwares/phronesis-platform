using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Classes;

public sealed class ClassQuestionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    private static readonly Guid Class = Guid.CreateVersion7();

    private static ClassQuestion Asked() => ClassQuestion.Ask(Class, Guid.CreateVersion7(), ClassQaRole.Learner, " What is a ratio? ", Now).Value;

    [Fact]
    public void Learners_and_guardians_ask_and_the_teacher_is_told()
    {
        var question = Asked();

        question.Body.ShouldBe("What is a ratio?");
        question.AnsweredAt.ShouldBeNull();
        question.DomainEvents.OfType<ClassQuestionAsked>().Single().OfferingId.ShouldBe(Class);
        ClassQuestion.Ask(Class, Guid.CreateVersion7(), ClassQaRole.Guardian, "Homework?", Now).IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData(ClassQaRole.Teacher)]
    [InlineData(ClassQaRole.Staff)]
    public void Teachers_and_staff_answer_rather_than_ask(ClassQaRole role) =>
        ClassQuestion.Ask(Class, Guid.CreateVersion7(), role, "Hi", Now).Error.ShouldBe(ClassQaErrors.OnlyMembersAsk);

    [Fact]
    public void Empty_or_long_questions_are_refused()
    {
        ClassQuestion.Ask(Class, Guid.CreateVersion7(), ClassQaRole.Learner, "  ", Now).Error.ShouldBeOfType<ValidationError>();
        ClassQuestion.Ask(Class, Guid.CreateVersion7(), ClassQaRole.Learner, new string('a', ClassQuestion.MaxBodyLength + 1), Now).Error.ShouldBeOfType<ValidationError>();
    }

    [Fact]
    public void The_first_answer_marks_it_answered_and_tells_the_asker()
    {
        var question = Asked();

        question.Answer(Guid.CreateVersion7(), ClassQaRole.Teacher, "A comparison of two amounts.", Now.AddHours(1)).IsSuccess.ShouldBeTrue();
        question.Answer(Guid.CreateVersion7(), ClassQaRole.Staff, "See page 4 too.", Now.AddHours(2)).IsSuccess.ShouldBeTrue();

        question.AnsweredAt.ShouldBe(Now.AddHours(1));
        question.Answers.Count.ShouldBe(2);
        question.Answers[1].ByStaff.ShouldBeTrue();
        question.DomainEvents.OfType<ClassQuestionAnswered>().Count().ShouldBe(2);
    }

    [Fact]
    public void Members_do_not_answer() =>
        Asked().Answer(Guid.CreateVersion7(), ClassQaRole.Learner, "I know!", Now).Error.ShouldBe(ClassQaErrors.OnlyTeacherAnswers);

    [Fact]
    public void Hidden_questions_need_a_reason_and_take_no_answers_until_shown()
    {
        var question = Asked();
        var staff = Guid.CreateVersion7();

        question.Hide(staff, " ", Now).Error.ShouldBeOfType<ValidationError>();
        question.Hide(staff, "Contact details.", Now).IsSuccess.ShouldBeTrue();
        question.IsHidden.ShouldBeTrue();
        question.HiddenReason.ShouldBe("Contact details.");
        question.Hide(staff, "Again", Now).Error.ShouldBe(ClassQaErrors.AlreadyHidden);
        question.Answer(Guid.CreateVersion7(), ClassQaRole.Teacher, "Ok", Now).Error.ShouldBe(ClassQaErrors.Hidden);

        question.Show().IsSuccess.ShouldBeTrue();
        question.Show().Error.ShouldBe(ClassQaErrors.NotHidden);
        question.Answer(Guid.CreateVersion7(), ClassQaRole.Teacher, "Ok", Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void An_answer_is_hidden_and_shown_on_its_own()
    {
        var question = Asked();
        question.Answer(Guid.CreateVersion7(), ClassQaRole.Teacher, "Page 12.", Now);
        var answer = question.Answers[0].Id;

        question.HideAnswer(answer, Guid.CreateVersion7(), "Wrong page.", Now).IsSuccess.ShouldBeTrue();
        question.Answers[0].IsHidden.ShouldBeTrue();
        question.IsHidden.ShouldBeFalse();
        question.ShowAnswer(answer).IsSuccess.ShouldBeTrue();
        question.HideAnswer(Guid.CreateVersion7(), Guid.CreateVersion7(), "x", Now).Error.ShouldBe(ClassQaErrors.NoSuchAnswer);
    }
}
