using System.Text.RegularExpressions;
using Phronesis.Application.Administration;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Notifications;

namespace Phronesis.Application.Tests.Notifications;

/// <summary>The catalogue of notice wording (P10.1) and how it is filled in.</summary>
public sealed partial class NoticeTemplateTests
{
    [GeneratedRegex(@"^[a-z]+\.[a-z_]+(\.[a-z_]+)?$")]
    private static partial Regex Code();

    [Fact]
    public void Templates_are_unique_described_and_fit_what_is_stored()
    {
        NoticeTemplates.All.Count.ShouldBeGreaterThan(70);
        NoticeTemplates.All.Select(t => t.Code).ShouldBeUnique();
        NoticeTemplates.All.ShouldAllBe(t => Code().IsMatch(t.Code) && t.Code.Length <= NoticeWording.MaxCodeLength);
        NoticeTemplates.All.Select(t => (t.Topic, t.Recipient, t.Name)).ShouldBeUnique("the editor tells them apart by these");
        NoticeTemplates.All.ShouldAllBe(t => t.BuiltIn.Title.Length <= NoticeWording.MaxTitleLength && t.BuiltIn.Message.Length <= NoticeWording.MaxMessageLength
            && (t.BuiltIn.Email ?? string.Empty).Length <= NoticeWording.MaxMessageLength);
    }

    [Fact]
    public void Every_template_reads_whole_with_the_sample_values()
    {
        foreach (var t in NoticeTemplates.All)
        {
            t.Placeholders.ShouldAllBe(p => NoticePlaceholders.Find(p) != null, t.Code);
            var text = NoticeWordings.BuiltIn.Of(t, t.Placeholders.Select(p => (p, NoticePlaceholders.Samples[p])).ToArray());
            (text.Title + text.Message + text.Email).ShouldNotContain("{", customMessage: t.Code);
        }

        NoticePlaceholders.All.ShouldAllBe(p => NoticeTemplates.All.Any(t => t.Placeholders.Contains(p.Name)), "a placeholder nothing uses");
    }

    [Fact]
    public void A_missing_value_is_a_mistake_in_the_sender_whatever_the_wording() =>
        Should.Throw<InvalidOperationException>(() => NoticeWordings.BuiltIn.Of(NoticeTemplates.RefundSent, ("amount", "KES 1")))
            .Message.ShouldContain("payments.refund_recorded needs a value for {reference}");

    [Fact]
    public void Wording_left_behind_by_a_changed_template_falls_back_to_the_built_in_one()
    {
        var wordings = new NoticeWordings(new Dictionary<string, NoticeWords>
        {
            [NoticeTemplates.LinkStartedForLearner.Code] = new("Hello {gone}", "Hello"),
        });
        wordings.Of(NoticeTemplates.LinkStartedForLearner, ("person", "Amina")).Title.ShouldBe("You're now linked to Amina");
    }

    [Fact]
    public void Settings_are_unique_and_their_defaults_are_within_limits()
    {
        SystemSettings.All.Select(s => s.Key).ShouldBeUnique();
        SystemSettings.All.ShouldAllBe(s => s.Allows(s.Default) && s.Min < s.Max);
        // A value stored before its limits were tightened doesn't apply.
        var snapshot = PlatformSnapshot.Default with { ChangedSettings = new Dictionary<string, int> { [SystemSettings.InvoiceDays.Key] = 99 } };
        snapshot[SystemSettings.InvoiceDays].ShouldBe(SystemSettings.InvoiceDays.Default);
    }
}
