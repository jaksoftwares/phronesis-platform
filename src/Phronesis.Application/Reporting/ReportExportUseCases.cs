using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Identity;
using Phronesis.Application.Notifications;
using Phronesis.Application.Support;
using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;
using Phronesis.Domain.Reporting;

namespace Phronesis.Application.Reporting;

public interface IReportExportRepository
{
    void Add(ReportExport export);

    Task<ReportExport?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Someone's exports, newest first.</summary>
    Task<IReadOnlyList<ReportExport>> ForAsync(Guid userId, int limit, CancellationToken cancellationToken);

    Task<int> WaitingAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>The longest-waiting export, or one whose run was cut short.</summary>
    Task<ReportExport?> NextAsync(DateTimeOffset now, CancellationToken cancellationToken);

    Task<IReadOnlyList<ReportExport>> PastKeepingAsync(DateTimeOffset now, CancellationToken cancellationToken);
}

/// <param name="Rows">The rows written, without the header.</param>
/// <param name="ExpiresAt">When the file is deleted.</param>
public sealed record ReportExportView(
    Guid Id, ReportKind Kind, DateOnly From, DateOnly To, int? Grade, string? Subject, string? Plan, ReportExportStatus Status, DateTimeOffset RequestedAt,
    DateTimeOffset? FinishedAt, int? Rows, long? SizeBytes, DateTimeOffset? ExpiresAt, string? FailureReason, string FileName)
{
    public static ReportExportView Of(ReportExport e, DateTimeOffset now) => new(
        e.Id, e.Kind, e.From, e.To, e.Grade, e.Subject, e.Plan,
        e.Status == ReportExportStatus.Ready && !e.IsDownloadableAt(now) ? ReportExportStatus.Expired : e.Status,
        e.RequestedAt, e.FinishedAt, e.Rows, e.SizeBytes, e.ExpiresAt, e.FailureReason, ReportRequest.Of(e).FileName);
}

// ---------------------------------------------------------------- the person who asks

/// <summary>Asks for a report's rows as a file, made in the background however many there are.</summary>
[Audited("reports.export_requested")]
public sealed record RequestReportExport(ReportRequest Request) : ICommand<ReportExportView>;

internal sealed class RequestReportExportHandler(IReportExportRepository exports, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<RequestReportExport, ReportExportView>
{
    public async Task<Result<ReportExportView>> Handle(RequestReportExport command, CancellationToken cancellationToken)
    {
        var r = command.Request;
        if (!user.HasPermission(ReportRules.PermissionFor(r.Kind)))
        {
            return ReportRules.MoneyNotAllowed;
        }

        if (ReportRules.Check(r) is { } invalid)
        {
            return invalid;
        }

        if (await exports.WaitingAsync(user.RequiredUserId, cancellationToken) >= ReportRules.MaxWaiting)
        {
            return ReportRules.TooManyWaiting;
        }

        var now = clock.UtcNow;
        var export = ReportExport.Request(r.ForExport(), user.RequiredUserId, now);
        exports.Add(export);
        audit.Record("reports.export_requested", nameof(ReportExport), export.Id.ToString(), after: export.Scope);
        return ReportExportView.Of(export, now);
    }
}

public sealed record ListMyReportExports : IQuery<IReadOnlyList<ReportExportView>>;

internal sealed class ListMyReportExportsHandler(IReportExportRepository exports, ICurrentUser user, IClock clock)
    : IQueryHandler<ListMyReportExports, IReadOnlyList<ReportExportView>>
{
    public async Task<Result<IReadOnlyList<ReportExportView>>> Handle(ListMyReportExports query, CancellationToken cancellationToken) =>
        (await exports.ForAsync(user.RequiredUserId, 50, cancellationToken)).Select(e => ReportExportView.Of(e, clock.UtcNow)).ToList();
}

public sealed record ReportExportFile(string FileName, Stream Content);

/// <summary>The finished file, for the person who asked while they may still see that report. Every download is recorded.</summary>
[Audited("reports.export_downloaded")]
public sealed record DownloadReportExport(Guid Id) : ICommand<ReportExportFile>;

internal sealed class DownloadReportExportHandler(IReportExportRepository exports, IFileStorage files, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<DownloadReportExport, ReportExportFile>
{
    public async Task<Result<ReportExportFile>> Handle(DownloadReportExport command, CancellationToken cancellationToken)
    {
        if (await exports.FindAsync(command.Id, cancellationToken) is not { } export || export.RequestedBy != user.RequiredUserId)
        {
            return ReportRules.NotFound;
        }

        if (!user.HasPermission(ReportRules.PermissionFor(export.Kind)))
        {
            return ReportRules.MoneyNotAllowed;
        }

        if (!export.IsDownloadableAt(clock.UtcNow) || await files.OpenReadAsync(export.FileKey!, cancellationToken) is not { } content)
        {
            return ReportRules.NotReady;
        }

        audit.Record("reports.export_downloaded", nameof(ReportExport), export.Id.ToString(), after: export.Scope);
        return new ReportExportFile(ReportRequest.Of(export).FileName, content);
    }
}

// ---------------------------------------------------------------- the background worker

/// <summary>An export to write, or nothing when none is waiting.</summary>
public sealed record ReportExportWork(Guid? Id, ReportRequest? Request);

/// <summary>Takes up the next export. Saved before the work starts, so writing a large file never holds a transaction open.</summary>
public sealed record TakeUpReportExport : ICommand<ReportExportWork>;

internal sealed class TakeUpReportExportHandler(IReportExportRepository exports, IClock clock) : ICommandHandler<TakeUpReportExport, ReportExportWork>
{
    public async Task<Result<ReportExportWork>> Handle(TakeUpReportExport command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        return await exports.NextAsync(now, cancellationToken) is { } export && export.Start(now)
            ? new ReportExportWork(export.Id, ReportRequest.Of(export))
            : new ReportExportWork(null, null);
    }
}

/// <param name="File">The file written, or null when the run failed.</param>
/// <param name="FailureReason">Why it will never work, in words for the person who asked; null to try again.</param>
public sealed record FinishReportExport(Guid Id, StoredFile? File, int Rows, string? FailureReason) : ICommand<bool>;

internal sealed class FinishReportExportHandler(IReportExportRepository exports, IClock clock) : ICommandHandler<FinishReportExport, bool>
{
    public async Task<Result<bool>> Handle(FinishReportExport command, CancellationToken cancellationToken)
    {
        if (await exports.FindAsync(command.Id, cancellationToken) is not { Status: ReportExportStatus.Running } export)
        {
            return ReportRules.NotFound;
        }

        if (command.File is { } file)
        {
            export.Complete(file.Key, file.SizeBytes, command.Rows, clock.UtcNow);
        }
        else
        {
            export.RunFailed(command.FailureReason, clock.UtcNow);
        }

        return true;
    }
}

/// <summary>Deletes files past their time. Returns how many.</summary>
public sealed record ClearOldReportExports : ICommand<int>;

internal sealed class ClearOldReportExportsHandler(IReportExportRepository exports, IFileStorage files, IClock clock) : ICommandHandler<ClearOldReportExports, int>
{
    public async Task<Result<int>> Handle(ClearOldReportExports command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var cleared = 0;
        foreach (var export in await exports.PastKeepingAsync(now, cancellationToken))
        {
            if (export.Expire(now) is { } key)
            {
                // Deleting a file that is already gone does nothing, so a run that fails here is safe to repeat.
                await files.DeleteAsync(key, cancellationToken);
                cleared++;
            }
        }

        return cleared;
    }
}

/// <summary>After commit: tells the person who asked that their file is ready, or that it couldn't be made.</summary>
internal sealed class TellRequesterAboutExport(
    IReportExportRepository exports, IIdentityRepository identity, ISupportEmails emails, INotifier notifier, IPlatformConfiguration platform)
    : IDomainEventHandler<ReportExportFinished>
{
    /// <summary>The Staff Console page that lists a person's exports.</summary>
    public const string Path = "/staff/reports/exports";

    public async Task Handle(ReportExportFinished domainEvent, CancellationToken cancellationToken)
    {
        if (await exports.FindAsync(domainEvent.ExportId, cancellationToken) is not { } export
            || await identity.FindUserAsync(domainEvent.RequestedBy, cancellationToken) is not { } person)
        {
            return;
        }

        var name = $"{export.Kind} report, {export.From:d MMM yyyy} to {export.To:d MMM yyyy}";
        var words = await platform.WordingsAsync(cancellationToken);
        var text = domainEvent.Ready
            ? words.Of(NoticeTemplates.ExportReady, ("export", name), ("days", ((int)ReportExport.KeepFor.TotalDays).ToString(System.Globalization.CultureInfo.InvariantCulture)))
            : words.Of(NoticeTemplates.ExportFailed, ("export", name));
        await notifier.TellAsync(
            domainEvent, domainEvent.Ready ? "reports.export_ready" : "reports.export_failed", person.Id, NotificationTopic.Account, text.Title, text.Message, Path,
            ct => emails.SendAsync(new EmailAddress(person.Email, person.DisplayName), text.Title, text.Email, null, "Open your report files", Path, ct), cancellationToken);
    }
}
