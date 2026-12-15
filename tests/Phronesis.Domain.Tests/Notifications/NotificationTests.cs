using Phronesis.Domain.Notifications;

namespace Phronesis.Domain.Tests.Notifications;

/// <summary>Notifications and email choices (P9.1).</summary>
public sealed class NotificationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 6, 0, 0, TimeSpan.Zero);
    private static readonly Guid User = Guid.CreateVersion7();

    private static Notification Make(EmailMode mode, string? path = "/learn/classes") =>
        Notification.Create(User, NotificationTopic.Classes, "classes.booking_confirmed", "key", "Booked", "Your class is booked.", path, mode, Now);

    [Theory]
    [InlineData(EmailMode.Immediately, EmailDelivery.Pending)]
    [InlineData(EmailMode.DailyDigest, EmailDelivery.Digest)]
    [InlineData(EmailMode.Off, EmailDelivery.None)]
    public void The_email_mode_decides_how_it_is_delivered(EmailMode mode, EmailDelivery expected) =>
        Make(mode).Email.ShouldBe(expected);

    [Theory]
    [InlineData(NotificationTopic.Account)]
    [InlineData(NotificationTopic.Payments)]
    [InlineData(NotificationTopic.Safeguarding)]
    public void Locked_topics_are_always_emailed_at_once(NotificationTopic topic)
    {
        NotificationTopics.Effective(topic, EmailMode.Off).ShouldBe(EmailMode.Immediately);
        NotificationTopics.Effective(topic, EmailMode.DailyDigest).ShouldBe(EmailMode.Immediately);
    }

    [Fact]
    public void Other_topics_follow_the_choice_and_default_to_immediately()
    {
        NotificationTopics.Effective(NotificationTopic.Classes, EmailMode.Off).ShouldBe(EmailMode.Off);
        NotificationTopics.Effective(NotificationTopic.Classes, null).ShouldBe(EmailMode.Immediately);
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("//evil.example")]
    [InlineData("learn/classes")]
    public void A_path_must_be_a_page_in_the_app(string path) =>
        Should.Throw<ArgumentException>(() => Make(EmailMode.Off, path));

    [Fact]
    public void Long_text_is_clipped()
    {
        var notice = Notification.Create(User, NotificationTopic.Classes, "e", "k", new string('t', 500), new string('m', 2000), null, EmailMode.Off, Now);
        notice.Title.Length.ShouldBe(Notification.MaxTitleLength);
        notice.Message.Length.ShouldBe(Notification.MaxMessageLength);
        notice.Title.ShouldEndWith("…");
    }

    [Fact]
    public void Marks_apply_only_from_the_right_state_and_keep_the_first_time()
    {
        var pending = Make(EmailMode.Immediately);
        pending.MarkDigested(Now);
        pending.Email.ShouldBe(EmailDelivery.Pending);
        pending.MarkEmailed(Now);
        pending.MarkEmailed(Now.AddHours(1));
        pending.Email.ShouldBe(EmailDelivery.Sent);
        pending.EmailedAt.ShouldBe(Now);

        var digest = Make(EmailMode.DailyDigest);
        digest.MarkEmailed(Now);
        digest.Email.ShouldBe(EmailDelivery.Digest);
        digest.MarkDigested(Now);
        digest.Email.ShouldBe(EmailDelivery.Digested);

        pending.MarkRead(Now);
        pending.MarkRead(Now.AddHours(1));
        pending.ReadAt.ShouldBe(Now);
    }
}
