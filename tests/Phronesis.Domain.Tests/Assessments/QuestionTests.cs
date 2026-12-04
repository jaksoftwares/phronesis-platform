using Phronesis.Domain.Assessments;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Assessments;

public sealed class QuestionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    private static QuestionDraft Draft(QuestionInput input) => QuestionRules.Draft(input).Value;

    private static QuestionVersion Version(QuestionInput input) => Question.Create(Guid.CreateVersion7(), Draft(input), Now).Current;

    private static QuestionInput Choice(int marks = 2) =>
        new(QuestionType.MultipleChoice, "What is 3/4 + 1/8?", marks, Difficulty.Medium, "Convert to eighths: 6/8 + 1/8 = 7/8.", null,
            Options: [("5/8", false), ("7/8", true), ("4/12", false)]);

    [Fact]
    public void Options_get_server_ids_and_a_choice_needs_exactly_one_right_answer()
    {
        var draft = Draft(Choice());
        draft.Key.Options.Select(o => o.Id).ShouldBe(["o1", "o2", "o3"]);

        QuestionRules.Draft(Choice() with { Options = [("5/8", true), ("7/8", true)] }).Error.ShouldBeOfType<ValidationError>();
        QuestionRules.Draft(Choice() with { Options = [("7/8", true)] }).Error.ShouldBeOfType<ValidationError>();
        QuestionRules.Draft(Choice() with { Options = [("7/8", true), (" 7/8 ", false)] }).Error.ShouldBeOfType<ValidationError>("the same option twice");
    }

    [Theory]
    [InlineData(QuestionType.TrueFalse)]
    [InlineData(QuestionType.LongAnswer)]
    [InlineData(QuestionType.Matching)]
    [InlineData(QuestionType.Ordering)]
    public void Each_type_needs_its_own_answer_key(QuestionType type) =>
        QuestionRules.Draft(new QuestionInput(type, "Question", 1, Difficulty.Easy, null, null)).Error.ShouldBeOfType<ValidationError>();

    [Fact]
    public void A_short_answer_is_marked_automatically_or_by_a_person()
    {
        QuestionRules.Draft(new QuestionInput(QuestionType.ShortAnswer, "Name the gas plants take in.", 1, Difficulty.Easy, null, null))
            .Error.ShouldBeOfType<ValidationError>("neither accepted answers nor a grading guide");

        var automatic = Version(new QuestionInput(QuestionType.ShortAnswer, "Name the gas plants take in.", 1, Difficulty.Easy, null, null,
            AcceptedAnswers: ["carbon dioxide", "CO2"]));
        automatic.Mark(new QuestionResponse(Text: "  Carbon   Dioxide ")).ShouldBe(new AutoMark(1, false));
        automatic.Mark(new QuestionResponse(Text: "oxygen")).ShouldBe(new AutoMark(0, false));
        automatic.Mark(new QuestionResponse(Text: "")).Score.ShouldBe(0);

        var byPerson = Version(new QuestionInput(QuestionType.ShortAnswer, "Explain osmosis in one sentence.", 2, Difficulty.Medium, null, "Water moves across a membrane."));
        byPerson.Mark(new QuestionResponse(Text: "anything")).ShouldBe(AutoMark.ByPerson);
    }

    [Fact]
    public void Single_answers_score_all_or_nothing()
    {
        var choice = Version(Choice(marks: 2));
        choice.Mark(new QuestionResponse(SelectedOptions: ["o2"])).Score.ShouldBe(2);
        choice.Mark(new QuestionResponse(SelectedOptions: ["o2", "o1"])).Score.ShouldBe(0, "two picks for a one-answer question");
        choice.Mark(new QuestionResponse()).Score.ShouldBe(0);

        var trueFalse = Version(new QuestionInput(QuestionType.TrueFalse, "The sun is a star.", 1, Difficulty.Easy, null, null, TrueAnswer: true));
        trueFalse.Mark(new QuestionResponse(TrueFalse: true)).Score.ShouldBe(1);
        trueFalse.Mark(new QuestionResponse(TrueFalse: false)).Score.ShouldBe(0);
    }

    [Fact]
    public void Multiple_select_loses_a_share_for_each_wrong_pick_and_never_goes_below_zero()
    {
        var question = Version(new QuestionInput(QuestionType.MultipleSelect, "Which are prime?", 4, Difficulty.Medium, null, null,
            Options: [("2", true), ("3", true), ("4", false), ("5", true), ("9", false)]));

        question.Mark(new QuestionResponse(SelectedOptions: ["o1", "o2", "o4"])).Score.ShouldBe(4);
        question.Mark(new QuestionResponse(SelectedOptions: ["o1", "o2"])).Score.ShouldBe(2.67m);
        question.Mark(new QuestionResponse(SelectedOptions: ["o1", "o2", "o3"])).Score.ShouldBe(1.33m);
        question.Mark(new QuestionResponse(SelectedOptions: ["o3", "o5"])).Score.ShouldBe(0);
    }

    [Fact]
    public void Matching_and_ordering_score_the_share_right()
    {
        var matching = Version(new QuestionInput(QuestionType.Matching, "Match each organ to its job.", 3, Difficulty.Easy, null, null,
            Pairs: [("Heart", "Pumps blood"), ("Lungs", "Exchange gases"), ("Kidneys", "Filter blood")]));
        matching.Mark(new QuestionResponse(Matches: new Dictionary<string, string> { ["p1"] = "p1", ["p2"] = "p2", ["p3"] = "p3" })).Score.ShouldBe(3);
        matching.Mark(new QuestionResponse(Matches: new Dictionary<string, string> { ["p1"] = "p1", ["p2"] = "p3", ["p3"] = "p2" })).Score.ShouldBe(1);

        var ordering = Version(new QuestionInput(QuestionType.Ordering, "Order the stages of mitosis.", 4, Difficulty.Hard, null, null,
            Order: ["Prophase", "Metaphase", "Anaphase", "Telophase"]));
        ordering.Mark(new QuestionResponse(Order: ["i1", "i2", "i3", "i4"])).Score.ShouldBe(4);
        ordering.Mark(new QuestionResponse(Order: ["i1", "i2", "i4", "i3"])).Score.ShouldBe(2);
        ordering.Mark(new QuestionResponse(Order: ["i1"])).Score.ShouldBe(1);
    }

    [Fact]
    public void Long_answers_always_go_to_a_person() =>
        Version(new QuestionInput(QuestionType.LongAnswer, "Discuss the causes of soil erosion.", 10, Difficulty.Hard, null, "Water, wind, overgrazing; 2 marks each with examples."))
            .Mark(new QuestionResponse(Text: "Rain washes soil away.")).ShouldBe(AutoMark.ByPerson);

    [Fact]
    public void Editing_changes_the_draft_in_place_until_an_assessment_locks_it_then_makes_a_new_version()
    {
        var question = Question.Create(Guid.CreateVersion7(), Draft(Choice()), Now);
        question.Edit(Draft(Choice(marks: 3)), question.AuthorUserId, Now).IsSuccess.ShouldBeTrue();
        question.Versions.Count.ShouldBe(1);
        question.Current.Marks.ShouldBe(3);

        question.LockCurrent().ShouldBe(1);
        question.Edit(Draft(Choice(marks: 5)), question.AuthorUserId, Now).IsSuccess.ShouldBeTrue();
        question.Versions.Select(v => (v.Number, v.Marks)).ShouldBe([(1, 3), (2, 5)], "version 1 stays as assessments saw it");

        question.Archive().IsSuccess.ShouldBeTrue();
        question.Edit(Draft(Choice()), question.AuthorUserId, Now).Error.ShouldBe(QuestionErrors.Archived);
    }
}
