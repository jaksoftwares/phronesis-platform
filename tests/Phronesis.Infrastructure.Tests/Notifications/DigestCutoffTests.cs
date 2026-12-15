using Phronesis.Infrastructure.Notifications;

namespace Phronesis.Infrastructure.Tests.Notifications;

/// <summary>The daily digest goes at 07:00 Nairobi time (04:00 UTC) and covers what came in before then.</summary>
public sealed class DigestCutoffTests
{
    [Theory]
    [InlineData("2026-12-15T04:00:00Z", "2026-12-15T04:00:00Z")]
    [InlineData("2026-12-15T10:30:00Z", "2026-12-15T04:00:00Z")]
    [InlineData("2026-12-15T03:59:00Z", "2026-12-14T04:00:00Z")]
    [InlineData("2026-12-15T22:00:00Z", "2026-12-15T04:00:00Z")]
    public void The_cutoff_is_the_last_7am_in_Nairobi_in_UTC(string now, string expected)
    {
        var cutoff = DigestSender.Cutoff(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture));
        cutoff.ShouldBe(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
        cutoff.Offset.ShouldBe(TimeSpan.Zero);
    }
}
