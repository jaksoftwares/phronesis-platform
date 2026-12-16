using System.Globalization;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Identity;
using Phronesis.Application.Notifications;
using Phronesis.Application.Support;
using Phronesis.Domain.Common;
using Phronesis.Domain.Compliance;
using Phronesis.Domain.Identity;
using Phronesis.Domain.Notifications;
using EmailAddress = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Application.Compliance;

/// <param name="Erased">The details are gone already; only the files and the last email are left.</param>
public sealed record DataRequestWork(Guid? Id, Guid UserId, DataRequestKind Kind, bool Erased);

/// <summary>Takes up the next request to carry out. Saved before the work starts, so the work never holds this transaction open.</summary>
public sealed record TakeUpDataRequest : ICommand<DataRequestWork>;

internal sealed class TakeUpDataRequestHandler(IDataRequestRepository requests, IClock clock) : ICommandHandler<TakeUpDataRequest, DataRequestWork>
{
    public async Task<Result<DataRequestWork>> Handle(TakeUpDataRequest command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        return await requests.NextAsync(now, cancellationToken) is { } r && r.Start(now)
            ? new DataRequestWork(r.Id, r.UserId, r.Kind, r.ErasedAt is not null)
            : new DataRequestWork(null, default, default, false);
    }
}

public sealed record FinishMyData(Guid Id, StoredFile File) : ICommand<bool>;

internal sealed class FinishMyDataHandler(IDataRequestRepository requests, IClock clock) : ICommandHandler<FinishMyData, bool>
{
    public async Task<Result<bool>> Handle(FinishMyData command, CancellationToken cancellationToken)
    {
        if (await requests.FindAsync(command.Id, cancellationToken) is not { Status: DataRequestStatus.Running, Kind: DataRequestKind.Copy } request)
        {
            return DataRequestErrors.NotFound;
        }

        request.CopyReady(command.File.Key, command.File.SizeBytes, clock.UtcNow);
        return true;
    }
}

public sealed record DataRequestRunFailed(Guid Id) : ICommand<bool>;

internal sealed class DataRequestRunFailedHandler(IDataRequestRepository requests, IClock clock) : ICommandHandler<DataRequestRunFailed, bool>
{
    public async Task<Result<bool>> Handle(DataRequestRunFailed command, CancellationToken cancellationToken)
    {
        (await requests.FindAsync(command.Id, cancellationToken))?.RunFailed(clock.UtcNow);
        return true;
    }
}

/// <summary>
/// Removes the account's details in one transaction: all of it or none. Checks again first, as things may have changed
/// since the approval. Returns false when the request went back to staff.
/// </summary>
[Audited("privacy.account_deleted")]
public sealed record EraseAccount(Guid RequestId) : ICommand<bool>;

internal sealed class EraseAccountHandler(
    IDataRequestRepository requests, IAccountEraser eraser, IIdentityRepository identity, ISessionRevoker sessions, IUnitOfWork unitOfWork, IAuditTrail audit, IClock clock)
    : ICommandHandler<EraseAccount, bool>
{
    public async Task<Result<bool>> Handle(EraseAccount command, CancellationToken cancellationToken)
    {
        if (await requests.FindAsync(command.RequestId, cancellationToken) is not { Status: DataRequestStatus.Running, Kind: DataRequestKind.Deletion, ErasedAt: null } request
            || await identity.FindUserAsync(request.UserId, cancellationToken) is not { } user)
        {
            return DataRequestErrors.NotFound;
        }

        var now = clock.UtcNow;
        var check = await eraser.CheckAsync(user.Id, now, cancellationToken);
        if (check.Blockers.Count > 0)
        {
            request.SendBack(string.Join(" ", check.Blockers));
            audit.Record("privacy.deletion_sent_back", nameof(DataRequest), request.Id.ToString(), after: new { request.UserId, request.Problem });
            return false;
        }

        // Every sign-in ends at once. Flushed, so the rows this writes are there to be removed with the rest.
        await sessions.EndAllAsync(user.Id, SessionEndReason.AccountStatusChanged, cancellationToken);
        var email = user.Email;
        user.Erase(now);
        await unitOfWork.FlushAsync(cancellationToken);

        var files = await eraser.EraseAsync(user.Id, email, now, cancellationToken);
        request.Erased(files, email, now);
        audit.Record("privacy.account_deleted", nameof(User), user.Id.ToString(), after: new { RequestId = request.Id, Files = files.Count });
        return true;
    }
}

/// <param name="Email">Where to say it is done.</param>
public sealed record ErasedAccount(IReadOnlyList<string> Files, string? Email, int Attempts);

public sealed record GetErasedAccount(Guid RequestId) : IQuery<ErasedAccount>;

internal sealed class GetErasedAccountHandler(IDataRequestRepository requests) : IQueryHandler<GetErasedAccount, ErasedAccount>
{
    public async Task<Result<ErasedAccount>> Handle(GetErasedAccount query, CancellationToken cancellationToken) =>
        await requests.FindAsync(query.RequestId, cancellationToken) is { ErasedAt: not null } r
            ? new ErasedAccount(r.FilesToDelete, r.FarewellEmail, r.Attempts)
            : DataRequestErrors.NotFound;
}

/// <summary>The files are gone and the person has been told: forgets the address.</summary>
public sealed record CompleteDeletion(Guid RequestId) : ICommand<bool>;

internal sealed class CompleteDeletionHandler(IDataRequestRepository requests, IClock clock) : ICommandHandler<CompleteDeletion, bool>
{
    public async Task<Result<bool>> Handle(CompleteDeletion command, CancellationToken cancellationToken)
    {
        if (await requests.FindAsync(command.RequestId, cancellationToken) is not { Status: DataRequestStatus.Running, ErasedAt: not null } request)
        {
            return DataRequestErrors.NotFound;
        }

        request.DeletionDone(clock.UtcNow);
        return true;
    }
}

/// <summary>Deletes the files of copies past their time. Returns how many.</summary>
public sealed record ClearOldDataCopies : ICommand<int>;

internal sealed class ClearOldDataCopiesHandler(IDataRequestRepository requests, IFileStorage files, IClock clock) : ICommandHandler<ClearOldDataCopies, int>
{
    public async Task<Result<int>> Handle(ClearOldDataCopies command, CancellationToken cancellationToken)
    {
        var cleared = 0;
        foreach (var request in await requests.PastKeepingAsync(clock.UtcNow, cancellationToken))
        {
            if (request.Expire(clock.UtcNow) is { } key)
            {
                await files.DeleteAsync(key, cancellationToken);
                cleared++;
            }
        }

        return cleared;
    }
}

// ---------------------------------------------------------------- telling people

/// <summary>After commit: tells the person, and the guardian who asked, where the request stands, and staff that one is waiting.</summary>
internal sealed class TellPeopleAboutDataRequests(
    IDataRequestRepository requests, IIdentityRepository identity, ISupportEmails emails, INotifier notifier, IPlatformConfiguration platform)
    : IDomainEventHandler<DataRequestChanged>
{
    public async Task Handle(DataRequestChanged domainEvent, CancellationToken cancellationToken)
    {
        if (await requests.FindAsync(domainEvent.RequestId, cancellationToken) is not { } request)
        {
            return;
        }

        var words = await platform.WordingsAsync(cancellationToken);
        var name = (await identity.FindUserAsync(request.UserId, cancellationToken))?.DisplayName ?? string.Empty;
        var both = new[] { request.UserId, request.RequestedBy }.Distinct().ToList();
        switch (request.Kind, domainEvent.Status)
        {
            case (DataRequestKind.Copy, DataRequestStatus.Completed):
                var days = ((int)DataRequest.KeepFor.TotalDays).ToString(CultureInfo.InvariantCulture);
                await TellAsync(domainEvent, NoticeTemplates.DataCopyReady, words.Of(NoticeTemplates.DataCopyReady, ("days", days)), both, null, cancellationToken);
                break;

            case (DataRequestKind.Copy, DataRequestStatus.Failed):
                await TellAsync(domainEvent, NoticeTemplates.DataCopyFailed, words.Of(NoticeTemplates.DataCopyFailed), both, null, cancellationToken);
                break;

            // Both hear of it when a guardian asks, so it surprises neither.
            case (DataRequestKind.Deletion, DataRequestStatus.Requested):
                await TellAsync(domainEvent, NoticeTemplates.DeletionRequested, words.Of(NoticeTemplates.DeletionRequested, ("person", name)), both, null, cancellationToken);
                var staff = (await requests.DecidersAsync(cancellationToken)).Except(both).ToList();
                await TellAsync(
                    domainEvent, NoticeTemplates.DeletionWaiting, words.Of(NoticeTemplates.DeletionWaiting, ("person", name)), staff, null, cancellationToken,
                    $"{DataRequestRules.StaffPath}/{request.Id}", "Open the request");
                break;

            case (DataRequestKind.Deletion, DataRequestStatus.Refused):
                await TellAsync(
                    domainEvent, NoticeTemplates.DeletionRefused, words.Of(NoticeTemplates.DeletionRefused, ("person", name)), both, request.RefusalReason, cancellationToken);
                break;

            // The deleted account has no inbox: the worker emailed its former address. This is for the guardian who asked.
            case (DataRequestKind.Deletion, DataRequestStatus.Completed):
                await TellAsync(domainEvent, NoticeTemplates.DeletionDone, words.Of(NoticeTemplates.DeletionDone), [request.RequestedBy], null, cancellationToken);
                break;
        }
    }

    private async Task TellAsync(
        IDomainEvent cause, NoticeTemplate template, NoticeText text, IReadOnlyList<Guid> userIds, string? quote, CancellationToken cancellationToken,
        string path = DataRequestRules.MemberPath, string button = "Open your privacy page")
    {
        foreach (var userId in userIds)
        {
            if (await identity.FindUserAsync(userId, cancellationToken) is { } person)
            {
                await notifier.TellAsync(
                    cause, template.Code, person.Id, NotificationTopic.Account, text.Title, text.Message, path,
                    ct => emails.SendAsync(new EmailAddress(person.Email, person.DisplayName), text.Title, text.Email, quote, button, path, ct), cancellationToken);
            }
        }
    }
}
