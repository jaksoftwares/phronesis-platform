using Phronesis.Domain.Reporting;

namespace Phronesis.Domain.Tests.Reporting;

public sealed class ReportExportTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    private static ReportExport New() =>
        ReportExport.Request(new ReportExportScope(ReportKind.Classes, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), 7, null, null), Guid.NewGuid(), Now);

    [Fact]
    public void A_run_that_goes_wrong_is_tried_again_up_to_three_times_then_the_person_is_told()
    {
        var export = New();
        for (var i = 1; i <= ReportExport.MaxAttempts; i++)
        {
            export.Start(Now).ShouldBeTrue();
            export.DomainEvents.ShouldBeEmpty();
            export.RunFailed(null, Now);
        }

        (export.Status, export.Attempts).ShouldBe((ReportExportStatus.Failed, 3));
        export.DomainEvents.Single().ShouldBeOfType<ReportExportFinished>().Ready.ShouldBeFalse();
        export.Start(Now).ShouldBeFalse();
    }

    [Fact]
    public void A_run_cut_short_is_taken_up_again_after_half_an_hour_and_not_for_ever()
    {
        var export = New();
        export.Start(Now).ShouldBeTrue();
        export.Start(Now.AddMinutes(29)).ShouldBeFalse("it may still be running");
        export.Start(Now.AddMinutes(30)).ShouldBeTrue();
        export.Start(Now.AddMinutes(60)).ShouldBeTrue();
        export.Start(Now.AddMinutes(90)).ShouldBeFalse();
        export.Status.ShouldBe(ReportExportStatus.Failed);
    }

    [Fact]
    public void A_reason_it_can_never_work_ends_it_at_once()
    {
        var export = New();
        export.Start(Now);
        export.RunFailed("Too large.", Now);
        (export.Status, export.FailureReason).ShouldBe((ReportExportStatus.Failed, "Too large."));
    }

    [Fact]
    public void A_finished_file_is_kept_for_seven_days()
    {
        var export = New();
        export.Start(Now);
        export.Complete("exports/2026/12/x.csv", 10, 1, Now);
        export.IsDownloadableAt(Now.AddDays(7).AddSeconds(-1)).ShouldBeTrue();
        export.Expire(Now.AddDays(6)).ShouldBeNull();
        export.IsDownloadableAt(Now.AddDays(7)).ShouldBeFalse();
        export.Expire(Now.AddDays(7)).ShouldBe("exports/2026/12/x.csv");
        (export.Status, export.FileKey).ShouldBe((ReportExportStatus.Expired, null));
    }
}
