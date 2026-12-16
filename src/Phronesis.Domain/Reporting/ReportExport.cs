using Phronesis.Domain.Common;

namespace Phronesis.Domain.Reporting;

public enum ReportKind
{
    Learners,
    Teachers,
    Content,
    Assessments,
    Classes,
    Subscriptions,
    Payments,
}

public enum ReportExportStatus
{
    /// <summary>Waiting its turn.</summary>
    Queued,

    /// <summary>The file is being written.</summary>
    Running,

    /// <summary>The file can be downloaded until <see cref="ReportExport.ExpiresAt"/>.</summary>
    Ready,

    /// <summary>It couldn't be written; see <see cref="ReportExport.FailureReason"/>.</summary>
    Failed,

    /// <summary>The file has been deleted.</summary>
    Expired,
}

public sealed record ReportExportFinished(Guid ExportId, Guid RequestedBy, bool Ready, DateTimeOffset At) : DomainEvent(At);

/// <summary>What an export covers: whole days in Kenyan time, both ends included, with the report's filters.</summary>
public sealed record ReportExportScope(ReportKind Kind, DateOnly From, DateOnly To, int? Grade, string? Subject, string? Plan);

/// <summary>
/// A report's rows written to a file in the background (P10.2), for reports too large to download at once. The file is
/// private to the person who asked, and deleted after <see cref="KeepFor"/>: it holds details of real people.
/// </summary>
public sealed class ReportExport : AggregateRoot
{
    public const int MaxAttempts = 3;

    public const int MaxFailureLength = 300;

    /// <summary>How long a finished file is kept.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

    /// <summary>A run that has taken this long was cut short (the server restarted) and is started again.</summary>
    public static readonly TimeSpan StalledAfter = TimeSpan.FromMinutes(30);

    private ReportExport()
    {
    }

    public Guid RequestedBy { get; private set; }

    public ReportKind Kind { get; private set; }

    public DateOnly From { get; private set; }

    public DateOnly To { get; private set; }

    public int? Grade { get; private set; }

    public string? Subject { get; private set; }

    public string? Plan { get; private set; }

    public ReportExportStatus Status { get; private set; }

    public DateTimeOffset RequestedAt { get; private set; }

    public DateTimeOffset? StartedAt { get; private set; }

    public DateTimeOffset? FinishedAt { get; private set; }

    public int Attempts { get; private set; }

    /// <summary>The rows written, without the header.</summary>
    public int? Rows { get; private set; }

    public long? SizeBytes { get; private set; }

    public string? FileKey { get; private set; }

    public DateTimeOffset? ExpiresAt { get; private set; }

    public string? FailureReason { get; private set; }

    public ReportExportScope Scope => new(Kind, From, To, Grade, Subject, Plan);

    public static ReportExport Request(ReportExportScope scope, Guid by, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new ReportExport
        {
            RequestedBy = by,
            Kind = scope.Kind,
            From = scope.From,
            To = scope.To,
            Grade = scope.Grade,
            Subject = scope.Subject,
            Plan = scope.Plan,
            Status = ReportExportStatus.Queued,
            RequestedAt = at,
        };
    }

    /// <summary>Takes it up, or takes it up again when an earlier run was cut short. False when it isn't waiting.</summary>
    public bool Start(DateTimeOffset at)
    {
        if (Status != ReportExportStatus.Queued && !(Status == ReportExportStatus.Running && StartedAt <= at - StalledAfter))
        {
            return false;
        }

        if (Attempts >= MaxAttempts)
        {
            Fail("The file couldn't be made. Try a shorter period, or try again later.", at);
            return false;
        }

        (Status, StartedAt, Attempts) = (ReportExportStatus.Running, at, Attempts + 1);
        return true;
    }

    public void Complete(string fileKey, long sizeBytes, int rows, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileKey);
        if (Status != ReportExportStatus.Running)
        {
            throw new InvalidOperationException("Only a running export finishes.");
        }

        (Status, FileKey, SizeBytes, Rows, FinishedAt, ExpiresAt) = (ReportExportStatus.Ready, fileKey, sizeBytes, rows, at, at + KeepFor);
        Raise(new ReportExportFinished(Id, RequestedBy, true, at));
    }

    /// <summary>A run went wrong: it goes back in the queue, unless it has had its last try or <paramref name="reason"/> says why it never will work.</summary>
    public void RunFailed(string? reason, DateTimeOffset at)
    {
        if (Status != ReportExportStatus.Running)
        {
            return;
        }

        if (reason is null && Attempts < MaxAttempts)
        {
            Status = ReportExportStatus.Queued;
            return;
        }

        Fail(reason ?? "The file couldn't be made. Try a shorter period, or try again later.", at);
    }

    public bool IsDownloadableAt(DateTimeOffset at) => Status == ReportExportStatus.Ready && FileKey is not null && ExpiresAt > at;

    /// <summary>Its time is up. Returns the file to delete, or null when there is nothing to do.</summary>
    public string? Expire(DateTimeOffset at)
    {
        if (Status != ReportExportStatus.Ready || ExpiresAt > at)
        {
            return null;
        }

        var key = FileKey;
        (Status, FileKey) = (ReportExportStatus.Expired, null);
        return key;
    }

    private void Fail(string reason, DateTimeOffset at)
    {
        (Status, FailureReason, FinishedAt) = (ReportExportStatus.Failed, reason.Length <= MaxFailureLength ? reason : reason[..MaxFailureLength], at);
        Raise(new ReportExportFinished(Id, RequestedBy, false, at));
    }
}
