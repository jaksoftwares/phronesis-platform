using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Tests.Classes;

public sealed class ClassOfferingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid Teacher = Guid.CreateVersion7();
    private static readonly Guid Staff = Guid.CreateVersion7();

    private static ClassTerms Terms(int capacity = 1, int duration = 60, Guid[]? topics = null, Guid[]? materials = null, string title = "Fractions clinic") =>
        new(title, "  Work through fractions.  ", 7, " Mathematics ", topics ?? [], capacity, duration, materials ?? []);

    private static Dictionary<string, string[]> Errors<T>(Result<T> result) => result.Error.ShouldBeOfType<ValidationError>().Errors.ToDictionary();

    private static ClassOffering Group(Guid? teacher = null) => ClassOffering.Create(ClassKind.Group, Terms(capacity: 25), teacher, Staff).Value;

    [Fact]
    public void A_new_class_is_a_tidy_draft()
    {
        var offering = ClassOffering.Create(ClassKind.OneToOne, Terms(), Teacher, Teacher).Value;

        (offering.Status, offering.Capacity, offering.SubjectCode, offering.Description, offering.TeacherUserId)
            .ShouldBe((ClassOfferingStatus.Draft, 1, "mathematics", "Work through fractions.", (Guid?)Teacher));
    }

    [Fact]
    public void A_one_to_one_class_is_for_one_learner_with_a_teacher()
    {
        Errors(ClassOffering.Create(ClassKind.OneToOne, Terms(capacity: 2), null, Staff)).Keys
            .ShouldBe(["teacherUserId", "capacity"], ignoreOrder: true);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(26)]
    public void A_group_class_has_two_to_twenty_five_places(int capacity) =>
        Errors(ClassOffering.Create(ClassKind.Group, Terms(capacity: capacity), null, Staff)).Keys.ShouldBe(["capacity"]);

    [Theory]
    [InlineData(15)]
    [InlineData(195)]
    [InlineData(50)]
    public void A_class_runs_thirty_to_a_hundred_and_eighty_minutes_in_quarter_hours(int minutes) =>
        Errors(ClassOffering.Create(ClassKind.Group, Terms(capacity: 10, duration: minutes), null, Staff)).Keys.ShouldBe(["durationMinutes"]);

    [Fact]
    public void Topics_materials_and_title_are_bounded()
    {
        var m = Guid.CreateVersion7();
        var errors = Errors(ClassOffering.Create(
            ClassKind.Group, Terms(capacity: 5, topics: [.. Enumerable.Range(0, 6).Select(_ => Guid.CreateVersion7())], materials: [m, m], title: " "), null, Staff));

        errors.Keys.ShouldBe(["title", "topicIds", "materialIds"], ignoreOrder: true);
    }

    [Fact]
    public void A_group_class_needs_a_teacher_before_it_is_published()
    {
        var offering = Group();

        offering.Publish(Now).Error!.Code.ShouldBe("classes.teacher_required");
        offering.AssignTeacher(Teacher, Now).IsSuccess.ShouldBeTrue();
        offering.Publish(Now).IsSuccess.ShouldBeTrue();

        (offering.Status, offering.PublishedAt).ShouldBe((ClassOfferingStatus.Published, (DateTimeOffset?)Now));
        offering.DomainEvents.OfType<ClassOfferingPublished>().Single().TeacherUserId.ShouldBe(Teacher);
    }

    [Fact]
    public void A_published_group_class_can_change_teacher_but_not_lose_one()
    {
        var offering = Group(Teacher);
        offering.Publish(Now);
        var other = Guid.CreateVersion7();

        offering.AssignTeacher(null, Now).Error!.Code.ShouldBe("classes.teacher_required");
        offering.AssignTeacher(other, Now).IsSuccess.ShouldBeTrue();

        var assigned = offering.DomainEvents.OfType<ClassTeacherAssigned>().Single();
        (assigned.FromTeacherUserId, assigned.ToTeacherUserId).ShouldBe(((Guid?)Teacher, (Guid?)other));
    }

    [Fact]
    public void A_one_to_one_class_stays_with_its_teacher()
    {
        var offering = ClassOffering.Create(ClassKind.OneToOne, Terms(), Teacher, Teacher).Value;

        offering.AssignTeacher(Guid.CreateVersion7(), Now).Error!.Code.ShouldBe("classes.one_to_one_teacher");
        offering.AssignTeacher(Teacher, Now).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Unpublishing_goes_back_to_draft_and_archiving_is_final()
    {
        var offering = Group(Teacher);
        offering.Unpublish(Now).Error!.Code.ShouldBe("classes.offering_not_published");
        offering.Publish(Now);

        offering.Unpublish(Now).IsSuccess.ShouldBeTrue();
        offering.Status.ShouldBe(ClassOfferingStatus.Draft);
        offering.Publish(Now.AddDays(1));
        offering.PublishedAt.ShouldBe(Now);

        offering.Archive(Now).IsSuccess.ShouldBeTrue();
        offering.DomainEvents.OfType<ClassOfferingWithdrawn>().Select(e => e.Archived).ShouldBe([false, true]);
        offering.Update(Terms(capacity: 10), Now).Error!.Code.ShouldBe("classes.offering_archived");
        offering.Publish(Now).Error!.Code.ShouldBe("classes.offering_archived");
        offering.Archive(Now).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Changing_a_published_class_tells_whoever_listens()
    {
        var offering = Group(Teacher);
        offering.Update(Terms(capacity: 12), Now).IsSuccess.ShouldBeTrue();
        offering.DomainEvents.OfType<ClassOfferingChanged>().ShouldBeEmpty();

        offering.Publish(Now);
        offering.Update(Terms(capacity: 12, duration: 90), Now).IsSuccess.ShouldBeTrue();

        (offering.Capacity, offering.DurationMinutes).ShouldBe((12, 90));
        offering.DomainEvents.OfType<ClassOfferingChanged>().ShouldHaveSingleItem();
    }

    [Fact]
    public void A_failed_update_changes_nothing()
    {
        var offering = Group(Teacher);

        offering.Update(Terms(capacity: 40, title: "New"), Now).IsFailure.ShouldBeTrue();

        (offering.Capacity, offering.Title).ShouldBe((25, "Fractions clinic"));
    }
}
