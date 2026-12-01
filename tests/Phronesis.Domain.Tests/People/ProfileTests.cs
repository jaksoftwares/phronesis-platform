using Phronesis.Domain.Common;
using Phronesis.Domain.People;

namespace Phronesis.Domain.Tests.People;

public sealed class ProfileTests
{
    private static readonly DateOnly Today = new(2026, 12, 1);
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 6, 0, 0, TimeSpan.Zero);
    private static readonly Guid UserId = Guid.CreateVersion7();

    private static Result<LearnerProfile> Learner(DateOnly born, params string[] subjects) =>
        LearnerProfile.Create(UserId, "PH26-000001", born, 8, 47, subjects.Length == 0 ? ["english", "mathematics"] : subjects, Now, Today);

    [Fact]
    public void A_learner_has_a_canonical_id_and_admission_number_and_sorted_subjects()
    {
        var learner = Learner(new DateOnly(2013, 5, 4), "mathematics", "english", "english").Value;

        learner.Id.ShouldNotBe(Guid.Empty);
        learner.AdmissionNumber.ShouldBe("PH26-000001");
        learner.Curriculum.ShouldBe(Curriculum.Cbc);
        learner.Status.ShouldBe(LearnerStatus.Active);
        learner.SubjectCodes.ShouldBe(["english", "mathematics"]);
        learner.DomainEvents.ShouldHaveSingleItem().ShouldBeOfType<LearnerProfileCreated>().LearnerId.ShouldBe(learner.Id);
    }

    [Fact]
    public void Under_eighteen_is_a_minor_until_the_eighteenth_birthday()
    {
        var learner = Learner(new DateOnly(2008, 12, 2)).Value;

        learner.AgeOn(Today).ShouldBe(17);
        learner.IsMinorOn(Today).ShouldBeTrue();
        learner.IsMinorOn(new DateOnly(2026, 12, 2)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(2020, 1, 1)]
    [InlineData(1900, 1, 1)]
    [InlineData(2027, 1, 1)]
    public void An_unlikely_date_of_birth_is_refused(int year, int month, int day) =>
        ((ValidationError)Learner(new DateOnly(year, month, day)).Error!).Errors.ShouldContainKey("dateOfBirth");

    [Fact]
    public void A_learner_needs_at_least_one_subject() =>
        ((ValidationError)LearnerProfile.Create(UserId, "PH26-000001", new DateOnly(2013, 5, 4), 8, 47, [" "], Now, Today).Error!)
            .Errors.ShouldContainKey("subjects");

    [Theory]
    [InlineData("0712 345 678", "+254712345678")]
    [InlineData("+254 712-345-678", "+254712345678")]
    [InlineData("254112345678", "+254112345678")]
    [InlineData("0112345678", "+254112345678")]
    [InlineData("0212345678", null)]
    [InlineData("071234567", null)]
    [InlineData("+255712345678", null)]
    [InlineData("", null)]
    public void Kenyan_mobile_numbers_are_normalised(string input, string? expected) =>
        KenyanPhoneNumber.Normalize(input).ShouldBe(expected);

    [Fact]
    public void A_guardian_needs_a_kenyan_mobile_number()
    {
        GuardianProfile.Create(UserId, 22, "0722 000 111").Value.PhoneNumber.ShouldBe("+254722000111");
        ((ValidationError)GuardianProfile.Create(UserId, 22, "12345").Error!).Errors.ShouldContainKey("phoneNumber");
    }
}
