using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;

namespace Phronesis.Domain.Tests.Notifications;

/// <summary>Announcements (P9.2): audience rules, scheduling and withdrawal.</summary>
public sealed class AnnouncementTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 6, 0, 0, TimeSpan.Zero);
    private static readonly AnnouncementAudience Learners = new([AnnouncementGroup.Learners], [], null);

    private static Announcement Draft(DateTimeOffset? showUntil = null) =>
        Announcement.Create("Exams", "They start on Monday.", Learners, showUntil, Guid.CreateVersion7(), Now).Value;

    private static string[] Problems(Result result) => ((ValidationError)result.Error!).Errors.Keys.ToArray();

    [Theory]
    [InlineData(new AnnouncementGroup[0], new int[0], false, "groups")]
    [InlineData(new[] { AnnouncementGroup.Learners, AnnouncementGroup.Learners }, new int[0], false, "groups")]
    [InlineData(new[] { AnnouncementGroup.Staff }, new[] { 7 }, false, "groups")]
    [InlineData(new[] { AnnouncementGroup.Staff }, new int[0], true, "groups")]
    [InlineData(new[] { AnnouncementGroup.Learners }, new[] { 13 }, false, "grades")]
    [InlineData(new[] { AnnouncementGroup.Learners }, new[] { 7 }, true, "grades")]
    public void Audiences_must_make_sense(AnnouncementGroup[] groups, int[] grades, bool forAClass, string problem)
    {
        var created = Announcement.Create("Title", "Body", new AnnouncementAudience(groups, grades, forAClass ? Guid.CreateVersion7() : null), null, Guid.Empty, Now);
        Problems(created).ShouldContain(problem);
    }

    [Fact]
    public void Title_and_body_are_required_and_trimmed()
    {
        Problems(Announcement.Create(" ", "", Learners, null, Guid.Empty, Now)).ShouldBe(["title", "body"], ignoreOrder: true);
        Announcement.Create("  Exams ", " Soon. ", Learners, null, Guid.Empty, Now).Value.Title.ShouldBe("Exams");
    }

    [Fact]
    public void Publishing_now_raises_the_event_once()
    {
        var a = Draft();
        a.Publish(null, Now).IsSuccess.ShouldBeTrue();
        (a.Status, a.PublishedAt).ShouldBe((AnnouncementStatus.Published, Now));
        a.DomainEvents.OfType<AnnouncementPublished>().ShouldHaveSingleItem();
        a.Publish(null, Now).IsFailure.ShouldBeTrue();
        a.Update("New", "Body", Learners, null, Now).IsFailure.ShouldBeTrue();
        a.IsShowing(Now).ShouldBeTrue();
    }

    [Fact]
    public void Scheduling_waits_for_its_time()
    {
        var a = Draft();
        a.Publish(Now.AddHours(2), Now).IsSuccess.ShouldBeTrue();
        a.Status.ShouldBe(AnnouncementStatus.Scheduled);
        a.DomainEvents.ShouldBeEmpty();

        a.PublishIfDue(Now.AddHours(1)).ShouldBeFalse();
        a.PublishIfDue(Now.AddHours(2)).ShouldBeTrue();
        a.Status.ShouldBe(AnnouncementStatus.Published);
        a.DomainEvents.OfType<AnnouncementPublished>().ShouldHaveSingleItem();
    }

    [Fact]
    public void Scheduling_is_limited_and_must_come_before_it_stops_showing()
    {
        Problems(Draft().Publish(Now + Announcement.MaxScheduleAhead + TimeSpan.FromMinutes(1), Now)).ShouldBe(["publishAt"]);
        Problems(Draft(showUntil: Now.AddDays(1)).Publish(Now.AddDays(2), Now)).ShouldBe(["publishAt"]);

        var scheduled = Draft(showUntil: Now.AddDays(3));
        scheduled.Publish(Now.AddDays(2), Now).IsSuccess.ShouldBeTrue();
        Problems(scheduled.Update("Exams", "Body", Learners, Now.AddDays(1), Now)).ShouldBe(["showUntil"]);
        scheduled.Title.ShouldBe("Exams");
    }

    [Fact]
    public void Withdrawing_unschedules_or_takes_down()
    {
        var scheduled = Draft();
        scheduled.Publish(Now.AddDays(1), Now);
        scheduled.Withdraw(Now).IsSuccess.ShouldBeTrue();
        (scheduled.Status, scheduled.PublishAt).ShouldBe((AnnouncementStatus.Draft, null));
        scheduled.Withdraw(Now).IsFailure.ShouldBeTrue();

        var published = Draft();
        published.Publish(null, Now);
        published.Withdraw(Now.AddHours(1)).IsSuccess.ShouldBeTrue();
        published.Status.ShouldBe(AnnouncementStatus.Withdrawn);
        published.IsShowing(Now.AddHours(1)).ShouldBeFalse();
    }

    [Fact]
    public void It_stops_showing_after_its_end()
    {
        var a = Draft(showUntil: Now.AddDays(1));
        a.Publish(null, Now);
        a.IsShowing(Now.AddHours(23)).ShouldBeTrue();
        a.IsShowing(Now.AddDays(1)).ShouldBeFalse();
    }
}
