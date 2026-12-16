using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Application.People;
using Phronesis.Domain.Common;
using Phronesis.Domain.Compliance;

namespace Phronesis.Application.Compliance;

public interface IDataRequestRepository
{
    void Add(DataRequest request);

    Task<DataRequest?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Requests about this person or made by them, newest first.</summary>
    Task<IReadOnlyList<DataRequest>> ForAsync(Guid userId, int limit, CancellationToken cancellationToken);

    /// <summary>One like it is waiting or being carried out.</summary>
    Task<bool> HasOpenAsync(Guid userId, DataRequestKind kind, CancellationToken cancellationToken);

    /// <summary>Requests waiting for staff first, the longest waiting at the top, then the rest, newest first.</summary>
    Task<PagedResult<DataRequest>> ListAsync(DataRequestKind? kind, DataRequestStatus? status, PageRequest page, CancellationToken cancellationToken);

    /// <summary>The longest-waiting request to carry out, or one whose run was cut short.</summary>
    Task<DataRequest?> NextAsync(DateTimeOffset now, CancellationToken cancellationToken);

    Task<IReadOnlyList<DataRequest>> PastKeepingAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Names and addresses, for the people a request mentions.</summary>
    Task<IReadOnlyDictionary<Guid, EmailAddress>> PeopleAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken);

    /// <summary>The staff who decide on requests.</summary>
    Task<IReadOnlyList<Guid>> DecidersAsync(CancellationToken cancellationToken);
}

/// <param name="Blockers">What must be settled before the account can be deleted, in words for staff.</param>
/// <param name="Notes">What else staff should know before approving.</param>
public sealed record AccountDeletionCheck(IReadOnlyList<string> Blockers, IReadOnlyList<string> Notes);

/// <summary>Removes an account's personal details, following the personal-data map (docs/specs/data-inventory.md).</summary>
public interface IAccountEraser
{
    Task<AccountDeletionCheck> CheckAsync(Guid userId, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Removes the details inside the current transaction. Returns the stored files that must be deleted next.</summary>
    /// <param name="email">The account's former address, to find invitations sent to it.</param>
    Task<IReadOnlyList<string>> EraseAsync(Guid userId, string email, DateTimeOffset now, CancellationToken cancellationToken);
}

public static class DataRequestRules
{
    /// <summary>The page in a person's account about their data.</summary>
    public const string MemberPath = "/account/privacy";

    public const string StaffPath = "/staff/privacy";

    public static readonly TimeSpan BetweenCopies = TimeSpan.FromDays(1);

    public static readonly Error AlreadyAsked = Error.Conflict("privacy.already_requested", "There is already a request like this being dealt with.");

    public static readonly Error CopyMadeToday = Error.Conflict("privacy.copy_made_today", "You already have a copy made in the last day. Download it, or ask again tomorrow.");

    public static readonly Error NotReady = Error.Conflict("privacy.copy_not_ready", "This copy isn't ready, or its file has been deleted. Ask for a new one.");

    /// <summary>Not found rather than forbidden, so it gives nothing away about whether the learner exists.</summary>
    public static readonly Error NotYourLearner = Error.NotFound(
        "privacy.not_your_learner", "You can ask to delete the account of a learner under 18 whose guardian you are. Adult learners ask for themselves.");

    public static readonly Error OwnRequest = Error.Forbidden("privacy.own_request", "Someone else has to decide on a request you made or that is about you.");

    public static readonly Error GuardianNeeded = new ValidationError(new Dictionary<string, string[]>
    {
        ["guardianAgreement"] = ["This learner is under 18 and asked without a guardian. Say which guardian agreed, when and how."],
    });

    public static Error Blocked(IReadOnlyList<string> blockers) => Error.Conflict("privacy.deletion_blocked", string.Join(" ", blockers));
}

// ---------------------------------------------------------------- views

/// <param name="ForSomeoneElse">The caller is the guardian who asked, not the person the request is about.</param>
/// <param name="DecideBy">For a deletion waiting for staff: when they aim to answer by.</param>
/// <param name="Problem">Why a copy couldn't be made.</param>
public sealed record MyDataRequest(
    Guid Id, DataRequestKind Kind, DataRequestStatus Status, bool ForSomeoneElse, string PersonName, DateTimeOffset RequestedAt, DateTimeOffset? DecideBy,
    DateTimeOffset? FinishedAt, string? RefusalReason, string? Problem, long? SizeBytes, DateTimeOffset? ExpiresAt, bool CanWithdraw);

/// <param name="Problem">Why an approved deletion came back, or why a copy couldn't be made.</param>
public sealed record DataRequestItem(
    Guid Id, DataRequestKind Kind, DataRequestStatus Status, Guid UserId, string PersonName, Guid RequestedBy, string RequestedByName, DateTimeOffset RequestedAt,
    DateTimeOffset? DecideBy, bool Overdue, string? DecidedByName, DateTimeOffset? DecidedAt, DateTimeOffset? FinishedAt, string? Problem);

/// <param name="NeedsGuardianAgreement">A learner under 18 asked without a guardian: approving needs a note of who agreed.</param>
/// <param name="Blockers">What must be settled first. Only while it waits for a decision.</param>
public sealed record DataRequestDetail(
    DataRequestItem Request, string? PersonEmail, string? Reason, string? RefusalReason, string? GuardianAgreement, bool NeedsGuardianAgreement,
    IReadOnlyList<string> Blockers, IReadOnlyList<string> Notes);

internal static class DataRequestViews
{
    public static MyDataRequest Mine(DataRequest r, Guid me, IReadOnlyDictionary<Guid, EmailAddress> people, DateTimeOffset now) => new(
        r.Id, r.Kind, r is { Kind: DataRequestKind.Copy, Status: DataRequestStatus.Completed } && !r.IsDownloadableAt(now) ? DataRequestStatus.Expired : r.Status,
        r.UserId != me, Name(people, r.UserId), r.RequestedAt, DecideBy(r), r.FinishedAt, r.RefusalReason,
        // Why staff have to look at a deletion again is for staff.
        r.Kind == DataRequestKind.Copy ? r.Problem : null, r.SizeBytes, r.ExpiresAt, r.Status == DataRequestStatus.Requested);

    public static DataRequestItem Item(DataRequest r, IReadOnlyDictionary<Guid, EmailAddress> people, DateTimeOffset now) => new(
        r.Id, r.Kind, r.Status, r.UserId, Name(people, r.UserId), r.RequestedBy, Name(people, r.RequestedBy), r.RequestedAt, DecideBy(r), DecideBy(r) < now,
        r.DecidedBy is { } by ? Name(people, by) : null, r.DecidedAt, r.FinishedAt, r.Problem);

    public static IReadOnlyCollection<Guid> PeopleIn(params IEnumerable<DataRequest> requests) =>
        requests.SelectMany(r => new[] { r.UserId, r.RequestedBy, r.DecidedBy }).OfType<Guid>().Distinct().ToList();

    private static DateTimeOffset? DecideBy(DataRequest r) => r.Status == DataRequestStatus.Requested ? r.RequestedAt + DataRequest.DecideWithin : null;

    private static string Name(IReadOnlyDictionary<Guid, EmailAddress> people, Guid id) => people.TryGetValue(id, out var p) ? p.DisplayName ?? p.Address : "Unknown";
}

// ---------------------------------------------------------------- the person

/// <summary>Asks for a copy of what is held about the person, made in the background.</summary>
[Audited("privacy.copy_request")]
public sealed record RequestMyData : ICommand<MyDataRequest>;

internal sealed class RequestMyDataHandler(IDataRequestRepository requests, IAuditTrail audit, ICurrentUser user, IClock clock) : ICommandHandler<RequestMyData, MyDataRequest>
{
    public async Task<Result<MyDataRequest>> Handle(RequestMyData command, CancellationToken cancellationToken)
    {
        var (me, now) = (user.RequiredUserId, clock.UtcNow);
        if (await requests.HasOpenAsync(me, DataRequestKind.Copy, cancellationToken))
        {
            return DataRequestRules.AlreadyAsked;
        }

        if ((await requests.ForAsync(me, 50, cancellationToken)).Any(r => r.UserId == me && r.IsDownloadableAt(now) && r.RequestedAt > now - DataRequestRules.BetweenCopies))
        {
            return DataRequestRules.CopyMadeToday;
        }

        var request = DataRequest.ForCopy(me, now);
        requests.Add(request);
        audit.Record("privacy.copy_request", nameof(DataRequest), request.Id.ToString());
        return DataRequestViews.Mine(request, me, await requests.PeopleAsync([me], cancellationToken), now);
    }
}

/// <summary>Asks for an account to be deleted: the person's own, or that of a learner under 18 by their guardian.</summary>
/// <param name="LearnerId">The learner, when a guardian asks.</param>
[Audited("privacy.deletion_request")]
public sealed record RequestAccountDeletion(Guid? LearnerId, string? Reason) : ICommand<MyDataRequest>;

internal sealed class RequestAccountDeletionValidator : AbstractValidator<RequestAccountDeletion>
{
    public RequestAccountDeletionValidator() =>
        RuleFor(c => c.Reason).MaximumLength(DataRequest.MaxReasonLength).WithMessage($"Keep it to {DataRequest.MaxReasonLength} characters.");
}

internal sealed class RequestAccountDeletionHandler(
    IDataRequestRepository requests, IGuardianLinkRepository links, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<RequestAccountDeletion, MyDataRequest>
{
    public async Task<Result<MyDataRequest>> Handle(RequestAccountDeletion command, CancellationToken cancellationToken)
    {
        var (me, now) = (user.RequiredUserId, clock.UtcNow);
        var about = me;
        if (command.LearnerId is { } learnerId)
        {
            if (await links.FindLearnerAsync(learnerId, cancellationToken) is not { } learner || !learner.IsMinorOn(KenyaTime.Today(now))
                || !(await links.ActiveForLearnerAsync(learnerId, cancellationToken)).Any(l => l.GuardianUserId == me && l.HasConsent))
            {
                return DataRequestRules.NotYourLearner;
            }

            about = learner.UserId;
        }

        if (await requests.HasOpenAsync(about, DataRequestKind.Deletion, cancellationToken))
        {
            return DataRequestRules.AlreadyAsked;
        }

        var request = DataRequest.ForDeletion(about, me, command.Reason, now);
        requests.Add(request);
        audit.Record("privacy.deletion_request", nameof(DataRequest), request.Id.ToString(), after: new { request.UserId });
        return DataRequestViews.Mine(request, me, await requests.PeopleAsync([about], cancellationToken), now);
    }
}

public sealed record ListMyDataRequests : IQuery<IReadOnlyList<MyDataRequest>>;

internal sealed class ListMyDataRequestsHandler(IDataRequestRepository requests, ICurrentUser user, IClock clock)
    : IQueryHandler<ListMyDataRequests, IReadOnlyList<MyDataRequest>>
{
    public async Task<Result<IReadOnlyList<MyDataRequest>>> Handle(ListMyDataRequests query, CancellationToken cancellationToken)
    {
        var mine = await requests.ForAsync(user.RequiredUserId, 50, cancellationToken);
        var people = await requests.PeopleAsync(DataRequestViews.PeopleIn(mine), cancellationToken);
        return mine.Select(r => DataRequestViews.Mine(r, user.RequiredUserId, people, clock.UtcNow)).ToList();
    }
}

/// <summary>Takes back a deletion request while it waits for staff. The person and the guardian who asked can both do it.</summary>
[Audited("privacy.deletion_withdraw")]
public sealed record WithdrawDeletionRequest(Guid Id) : ICommand<Unit>;

internal sealed class WithdrawDeletionRequestHandler(IDataRequestRepository requests, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<WithdrawDeletionRequest, Unit>
{
    public async Task<Result<Unit>> Handle(WithdrawDeletionRequest command, CancellationToken cancellationToken)
    {
        if (await requests.FindAsync(command.Id, cancellationToken) is not { Kind: DataRequestKind.Deletion } request
            || (request.UserId != user.RequiredUserId && request.RequestedBy != user.RequiredUserId))
        {
            return DataRequestErrors.NotFound;
        }

        var withdrawn = request.Withdraw(clock.UtcNow);
        if (withdrawn.IsFailure)
        {
            return withdrawn.Error;
        }

        audit.Record("privacy.deletion_withdraw", nameof(DataRequest), request.Id.ToString());
        return Unit.Value;
    }
}

public sealed record MyDataFile(string FileName, Stream Content);

/// <summary>The finished copy, only ever for the person it is about. Every download is recorded.</summary>
[Audited("privacy.copy_download")]
public sealed record DownloadMyData(Guid Id) : ICommand<MyDataFile>;

internal sealed class DownloadMyDataHandler(IDataRequestRepository requests, IFileStorage files, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<DownloadMyData, MyDataFile>
{
    public async Task<Result<MyDataFile>> Handle(DownloadMyData command, CancellationToken cancellationToken)
    {
        if (await requests.FindAsync(command.Id, cancellationToken) is not { Kind: DataRequestKind.Copy } request || request.UserId != user.RequiredUserId)
        {
            return DataRequestErrors.NotFound;
        }

        if (!request.IsDownloadableAt(clock.UtcNow) || await files.OpenReadAsync(request.FileKey!, cancellationToken) is not { } content)
        {
            return DataRequestRules.NotReady;
        }

        audit.Record("privacy.copy_download", nameof(DataRequest), request.Id.ToString());
        return new MyDataFile($"phronesis-my-data-{KenyaTime.Today(request.RequestedAt):yyyy-MM-dd}.zip", content);
    }
}

// ---------------------------------------------------------------- staff

/// <summary>Only deletions wait for staff; copies are listed for the record.</summary>
public sealed record ListDataRequests(DataRequestKind? Kind, DataRequestStatus? Status, int Page = 1, int Size = PageRequest.DefaultSize) : IQuery<PagedResult<DataRequestItem>>;

internal sealed class ListDataRequestsHandler(IDataRequestRepository requests, IClock clock) : IQueryHandler<ListDataRequests, PagedResult<DataRequestItem>>
{
    public async Task<Result<PagedResult<DataRequestItem>>> Handle(ListDataRequests query, CancellationToken cancellationToken)
    {
        var page = await requests.ListAsync(query.Kind, query.Status, new PageRequest(query.Page, query.Size), cancellationToken);
        var people = await requests.PeopleAsync(DataRequestViews.PeopleIn(page.Items), cancellationToken);
        return new PagedResult<DataRequestItem>(page.Items.Select(r => DataRequestViews.Item(r, people, clock.UtcNow)).ToList(), page.Page, page.Size, page.TotalItems);
    }
}

/// <summary>Builds what staff see of one request, and knows whether a guardian's agreement is needed.</summary>
internal sealed class DataRequestDesk(IDataRequestRepository requests, IPeopleRepository people, IAccountEraser eraser, IClock clock)
{
    /// <summary>A learner under 18 asked without a guardian.</summary>
    public async Task<bool> NeedsGuardianAsync(DataRequest request, CancellationToken cancellationToken) =>
        request.RequestedBy == request.UserId
        && await people.FindLearnerByUserAsync(request.UserId, cancellationToken) is { } learner && learner.IsMinorOn(KenyaTime.Today(clock.UtcNow));

    public async Task<DataRequestDetail> DetailAsync(DataRequest request, CancellationToken cancellationToken)
    {
        var names = await requests.PeopleAsync(DataRequestViews.PeopleIn(request), cancellationToken);
        var waiting = request is { Kind: DataRequestKind.Deletion, Status: DataRequestStatus.Requested };
        var check = waiting ? await eraser.CheckAsync(request.UserId, clock.UtcNow, cancellationToken) : new AccountDeletionCheck([], []);
        return new DataRequestDetail(
            DataRequestViews.Item(request, names, clock.UtcNow), names.TryGetValue(request.UserId, out var person) ? person.Address : null,
            request.Reason, request.RefusalReason, request.GuardianAgreement, waiting && await NeedsGuardianAsync(request, cancellationToken), check.Blockers, check.Notes);
    }
}

public sealed record GetDataRequest(Guid Id) : IQuery<DataRequestDetail>;

internal sealed class GetDataRequestHandler(IDataRequestRepository requests, DataRequestDesk desk) : IQueryHandler<GetDataRequest, DataRequestDetail>
{
    public async Task<Result<DataRequestDetail>> Handle(GetDataRequest query, CancellationToken cancellationToken) =>
        await requests.FindAsync(query.Id, cancellationToken) is { } request ? await desk.DetailAsync(request, cancellationToken) : DataRequestErrors.NotFound;
}

/// <summary>Approves a deletion. It is carried out shortly after and can't be undone.</summary>
/// <param name="GuardianAgreement">For a learner under 18 who asked without a guardian: which guardian agreed, when and how.</param>
[Audited("privacy.deletion_approve")]
public sealed record ApproveDeletionRequest(Guid Id, string? GuardianAgreement) : ICommand<DataRequestDetail>;

internal sealed class ApproveDeletionRequestValidator : AbstractValidator<ApproveDeletionRequest>
{
    public ApproveDeletionRequestValidator() =>
        RuleFor(c => c.GuardianAgreement).MaximumLength(DataRequest.MaxReasonLength).WithMessage($"Keep it to {DataRequest.MaxReasonLength} characters.");
}

internal sealed class ApproveDeletionRequestHandler(
    IDataRequestRepository requests, DataRequestDesk desk, IAccountEraser eraser, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<ApproveDeletionRequest, DataRequestDetail>
{
    public async Task<Result<DataRequestDetail>> Handle(ApproveDeletionRequest command, CancellationToken cancellationToken)
    {
        if (await requests.FindAsync(command.Id, cancellationToken) is not { Kind: DataRequestKind.Deletion } request)
        {
            return DataRequestErrors.NotFound;
        }

        var me = user.RequiredUserId;
        if (request.UserId == me || request.RequestedBy == me)
        {
            return DataRequestRules.OwnRequest;
        }

        if (request.Status != DataRequestStatus.Requested)
        {
            return DataRequestErrors.NotWaiting;
        }

        var needsGuardian = await desk.NeedsGuardianAsync(request, cancellationToken);
        if (needsGuardian && string.IsNullOrWhiteSpace(command.GuardianAgreement))
        {
            return DataRequestRules.GuardianNeeded;
        }

        var check = await eraser.CheckAsync(request.UserId, clock.UtcNow, cancellationToken);
        if (check.Blockers.Count > 0)
        {
            return DataRequestRules.Blocked(check.Blockers);
        }

        var approved = request.Approve(needsGuardian ? command.GuardianAgreement : null, me, clock.UtcNow);
        if (approved.IsFailure)
        {
            return approved.Error;
        }

        audit.Record("privacy.deletion_approve", nameof(DataRequest), request.Id.ToString(), after: new { request.UserId, GuardianAgreed = needsGuardian });
        return await desk.DetailAsync(request, cancellationToken);
    }
}

/// <param name="Reason">The person reads it.</param>
[Audited("privacy.deletion_refuse")]
public sealed record RefuseDeletionRequest(Guid Id, string Reason) : ICommand<DataRequestDetail>;

internal sealed class RefuseDeletionRequestValidator : AbstractValidator<RefuseDeletionRequest>
{
    public RefuseDeletionRequestValidator() =>
        RuleFor(c => c.Reason).Must(r => !string.IsNullOrWhiteSpace(r)).WithMessage("Say why, and what the person can do next.")
            .MaximumLength(DataRequest.MaxReasonLength).WithMessage($"Keep it to {DataRequest.MaxReasonLength} characters.");
}

internal sealed class RefuseDeletionRequestHandler(IDataRequestRepository requests, DataRequestDesk desk, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<RefuseDeletionRequest, DataRequestDetail>
{
    public async Task<Result<DataRequestDetail>> Handle(RefuseDeletionRequest command, CancellationToken cancellationToken)
    {
        if (await requests.FindAsync(command.Id, cancellationToken) is not { Kind: DataRequestKind.Deletion } request)
        {
            return DataRequestErrors.NotFound;
        }

        if (request.UserId == user.RequiredUserId || request.RequestedBy == user.RequiredUserId)
        {
            return DataRequestRules.OwnRequest;
        }

        var refused = request.Refuse(command.Reason, user.RequiredUserId, clock.UtcNow);
        if (refused.IsFailure)
        {
            return refused.Error;
        }

        audit.Record("privacy.deletion_refuse", nameof(DataRequest), request.Id.ToString(), after: new { request.UserId });
        return await desk.DetailAsync(request, cancellationToken);
    }
}
