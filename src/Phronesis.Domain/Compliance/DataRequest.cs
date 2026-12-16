using Phronesis.Domain.Common;

namespace Phronesis.Domain.Compliance;

public enum DataRequestKind
{
    /// <summary>A copy of the person's data.</summary>
    Copy,

    /// <summary>Delete the account and the personal details in it.</summary>
    Deletion,
}

public enum DataRequestStatus
{
    /// <summary>A deletion waiting for staff to approve or refuse it.</summary>
    Requested,

    /// <summary>The person, or the guardian who asked, changed their mind.</summary>
    Withdrawn,

    Refused,

    /// <summary>Waiting its turn to be carried out.</summary>
    Queued,

    Running,

    /// <summary>Done. A copy can be downloaded until <see cref="DataRequest.ExpiresAt"/>.</summary>
    Completed,

    /// <summary>The copy couldn't be made.</summary>
    Failed,

    /// <summary>The copy's file has been deleted.</summary>
    Expired,
}

/// <summary>Raised when the person, the guardian who asked, or staff should be told something.</summary>
public sealed record DataRequestChanged(Guid RequestId, DataRequestStatus Status, DateTimeOffset At) : DomainEvent(At);

/// <summary>
/// Someone using their rights over their personal data (P10.4, Kenya's Data Protection Act 2019): a copy of it, or its
/// deletion. A copy is made without asking staff. A deletion needs a member of staff's approval, and then can't be undone.
/// </summary>
public sealed class DataRequest : AggregateRoot
{
    public const int MaxReasonLength = 500;
    public const int MaxAttempts = 3;

    /// <summary>How long a finished copy is kept.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

    /// <summary>The goal for deciding on a deletion.</summary>
    public static readonly TimeSpan DecideWithin = TimeSpan.FromDays(14);

    /// <summary>A run that has taken this long was cut short (the server restarted) and is started again.</summary>
    public static readonly TimeSpan StalledAfter = TimeSpan.FromMinutes(30);

    private List<string> _filesToDelete = [];

    private DataRequest()
    {
    }

    /// <summary>Whose data it is.</summary>
    public Guid UserId { get; private set; }

    /// <summary>Who asked: the person, or a guardian of a learner under 18.</summary>
    public Guid RequestedBy { get; private set; }

    public DataRequestKind Kind { get; private set; }

    public DataRequestStatus Status { get; private set; }

    /// <summary>Why, if they chose to say. Cleared once the account is deleted.</summary>
    public string? Reason { get; private set; }

    public DateTimeOffset RequestedAt { get; private set; }

    public Guid? DecidedBy { get; private set; }

    public DateTimeOffset? DecidedAt { get; private set; }

    /// <summary>Why it was refused. The person reads it.</summary>
    public string? RefusalReason { get; private set; }

    /// <summary>For a learner under 18 who asked alone: who agreed, and how staff know. Cleared once the account is deleted.</summary>
    public string? GuardianAgreement { get; private set; }

    public DateTimeOffset? StartedAt { get; private set; }

    public int Attempts { get; private set; }

    /// <summary>When the account's details were removed. Its files go next, then the request is completed.</summary>
    public DateTimeOffset? ErasedAt { get; private set; }

    public DateTimeOffset? FinishedAt { get; private set; }

    /// <summary>Why an approved deletion came back to staff, or why a copy couldn't be made.</summary>
    public string? Problem { get; private set; }

    public string? FileKey { get; private set; }

    public long? SizeBytes { get; private set; }

    public DateTimeOffset? ExpiresAt { get; private set; }

    /// <summary>Stored files still to delete after the account's details were removed.</summary>
    public IReadOnlyList<string> FilesToDelete => _filesToDelete;

    /// <summary>Where to say it is done. Held only between removing the details and sending that email.</summary>
    public string? FarewellEmail { get; private set; }

    public static DataRequest ForCopy(Guid userId, DateTimeOffset at) => new()
    {
        UserId = userId, RequestedBy = userId, Kind = DataRequestKind.Copy, Status = DataRequestStatus.Queued, RequestedAt = at,
    };

    public static DataRequest ForDeletion(Guid userId, Guid requestedBy, string? reason, DateTimeOffset at)
    {
        var request = new DataRequest
        {
            UserId = userId, RequestedBy = requestedBy, Kind = DataRequestKind.Deletion, Status = DataRequestStatus.Requested,
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(), RequestedAt = at,
        };
        request.Raise(new DataRequestChanged(request.Id, request.Status, at));
        return request;
    }

    public Result Withdraw(DateTimeOffset at)
    {
        if (Status != DataRequestStatus.Requested)
        {
            return Result.Failure(DataRequestErrors.NotWaiting);
        }

        (Status, FinishedAt, Problem) = (DataRequestStatus.Withdrawn, at, null);
        return Result.Success();
    }

    public Result Refuse(string reason, Guid by, DateTimeOffset at)
    {
        if (Status != DataRequestStatus.Requested)
        {
            return Result.Failure(DataRequestErrors.NotWaiting);
        }

        (Status, RefusalReason, DecidedBy, DecidedAt, FinishedAt, Problem) = (DataRequestStatus.Refused, reason.Trim(), by, at, at, null);
        Raise(new DataRequestChanged(Id, Status, at));
        return Result.Success();
    }

    public Result Approve(string? guardianAgreement, Guid by, DateTimeOffset at)
    {
        if (Status != DataRequestStatus.Requested)
        {
            return Result.Failure(DataRequestErrors.NotWaiting);
        }

        (Status, GuardianAgreement, DecidedBy, DecidedAt, Problem, Attempts) =
            (DataRequestStatus.Queued, string.IsNullOrWhiteSpace(guardianAgreement) ? null : guardianAgreement.Trim(), by, at, null, 0);
        return Result.Success();
    }

    /// <summary>Takes it up, or takes it up again when an earlier run was cut short. False when there is nothing to do.</summary>
    public bool Start(DateTimeOffset at)
    {
        if (Status != DataRequestStatus.Queued && !(Status == DataRequestStatus.Running && StartedAt <= at - StalledAfter))
        {
            return false;
        }

        // Once the details are gone the files must follow, however many tries it takes.
        if (Attempts >= MaxAttempts && ErasedAt is null)
        {
            GiveUp(at);
            return false;
        }

        (Status, StartedAt, Attempts) = (DataRequestStatus.Running, at, Attempts + 1);
        return true;
    }

    /// <summary>The copy is ready to download.</summary>
    public void CopyReady(string fileKey, long sizeBytes, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileKey);
        MustBeRunning();
        (Status, FileKey, SizeBytes, FinishedAt, ExpiresAt) = (DataRequestStatus.Completed, fileKey, sizeBytes, at, at + KeepFor);
        Raise(new DataRequestChanged(Id, Status, at));
    }

    /// <summary>Something has changed since the approval (a class was booked, say): staff decide again.</summary>
    public void SendBack(string problem)
    {
        MustBeRunning();
        (Status, Problem, StartedAt) = (DataRequestStatus.Requested, problem, null);
    }

    /// <summary>The account's details have been removed, in the same transaction.</summary>
    public void Erased(IEnumerable<string> files, string email, DateTimeOffset at)
    {
        MustBeRunning();
        _filesToDelete = files.Distinct(StringComparer.Ordinal).ToList();
        (ErasedAt, FarewellEmail, Reason, GuardianAgreement) = (at, email, null, null);
    }

    /// <summary>The files are gone and the person has been told.</summary>
    public void DeletionDone(DateTimeOffset at)
    {
        MustBeRunning();
        if (ErasedAt is null)
        {
            throw new InvalidOperationException("The account's details haven't been removed.");
        }

        _filesToDelete = [];
        (Status, FarewellEmail, FinishedAt) = (DataRequestStatus.Completed, null, at);
        if (RequestedBy != UserId)
        {
            Raise(new DataRequestChanged(Id, Status, at));
        }
    }

    /// <summary>
    /// A run went wrong. It is tried again, up to <see cref="MaxAttempts"/> times. Once the details are gone it stays
    /// running, and is taken up again after <see cref="StalledAfter"/> until the files are deleted too.
    /// </summary>
    public void RunFailed(DateTimeOffset at)
    {
        if (Status != DataRequestStatus.Running || ErasedAt is not null)
        {
            return;
        }

        if (Attempts >= MaxAttempts)
        {
            GiveUp(at);
        }
        else
        {
            Status = DataRequestStatus.Queued;
        }
    }

    public bool IsDownloadableAt(DateTimeOffset at) => Kind == DataRequestKind.Copy && Status == DataRequestStatus.Completed && at < ExpiresAt;

    /// <summary>Forgets the copy's file; returns its key to delete, or null when it isn't due.</summary>
    public string? Expire(DateTimeOffset at)
    {
        if (Kind != DataRequestKind.Copy || Status != DataRequestStatus.Completed || at < ExpiresAt)
        {
            return null;
        }

        var key = FileKey;
        (Status, FileKey) = (DataRequestStatus.Expired, null);
        return key;
    }

    private void GiveUp(DateTimeOffset at)
    {
        if (Kind == DataRequestKind.Copy)
        {
            (Status, FinishedAt, Problem) = (DataRequestStatus.Failed, at, "Your copy couldn't be made. Try again later, or contact support.");
            Raise(new DataRequestChanged(Id, Status, at));
        }
        else
        {
            (Status, StartedAt, Problem) = (DataRequestStatus.Requested, null, "The deletion failed and nothing was removed. Approve it again, or ask for technical help.");
        }
    }

    private void MustBeRunning()
    {
        if (Status != DataRequestStatus.Running)
        {
            throw new InvalidOperationException("Only a request being carried out can move on.");
        }
    }
}

public static class DataRequestErrors
{
    public static readonly Error NotFound = Error.NotFound("privacy.request_not_found", "There is no such request.");

    public static readonly Error NotWaiting = Error.Conflict("privacy.request_not_waiting", "This request isn't waiting for a decision any more.");
}
