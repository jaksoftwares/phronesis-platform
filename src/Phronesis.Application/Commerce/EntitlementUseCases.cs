using Phronesis.Application.Abstractions;
using Phronesis.Application.Content;
using Phronesis.Application.Identity;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Commerce;

public interface IEntitlementRepository
{
    void Add(Entitlement entitlement);

    Task<Entitlement?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Every entitlement the person was ever granted, newest first.</summary>
    Task<IReadOnlyList<Entitlement>> ForUserAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Those not revoked whose time window contains <paramref name="at"/>, optionally for one key.</summary>
    Task<IReadOnlyList<Entitlement>> CurrentAsync(Guid userId, string? key, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Those that came from one source (a subscription or order item).</summary>
    Task<IReadOnlyList<Entitlement>> FromSourceAsync(Guid sourceId, CancellationToken cancellationToken);

    /// <summary>The people who hold this key now.</summary>
    Task<IReadOnlyList<Guid>> HoldersAsync(string key, DateTimeOffset at, CancellationToken cancellationToken);
}

/// <summary>How an entitlement stands now.</summary>
public enum EntitlementState
{
    Active,
    Scheduled,
    UsedUp,
    Ended,
    Revoked,
    Suspended,
}

public sealed record EntitlementView(
    Guid Id, string Key, int? Quantity, int Used, int? Remaining, IReadOnlyList<int>? Grades, DateTimeOffset StartsAt, DateTimeOffset? EndsAt,
    EntitlementSource Source, string? Reason, EntitlementState State, DateTimeOffset? RevokedAt, string? RevokedReason)
{
    public static EntitlementView Of(Entitlement e, DateTimeOffset now) => new(
        e.Id, e.Key, e.Quantity, e.Used, e.Remaining, e.Grades, e.StartsAt, e.EndsAt, e.Source, e.Reason,
        e.RevokedAt is not null ? EntitlementState.Revoked
        : e.SuspendedAt is not null ? EntitlementState.Suspended
        : e.StartsAt > now ? EntitlementState.Scheduled
        : e.EndsAt is { } end && end <= now ? EntitlementState.Ended
        : e.Remaining is 0 ? EntitlementState.UsedUp
        : EntitlementState.Active,
        e.RevokedAt, e.RevokedReason);
}

public static class EntitlementErrors
{
    public static readonly Error NotFound = Error.NotFound("commerce.entitlement_not_found", "There is no such entitlement.");

    public static readonly Error PersonNotFound = Error.NotFound("commerce.person_not_found", "There is no such person.");

    public static readonly Error NotForYourself = Error.Forbidden("commerce.grant_to_self", "You can't grant access to yourself. Ask another member of staff.");

    public static readonly Error NoneLeft = Error.Conflict("commerce.entitlement_none", "There's nothing left to use for this.");
}

/// <summary>
/// The entitlement engine (P7.2) for other modules: subscriptions and purchases grant through it, booking uses
/// credits through it (Phase 8), refunds and cancellations revoke through it. Callers save the unit of work.
/// </summary>
public sealed class EntitlementLedger(IEntitlementRepository entitlements, IClock clock)
{
    public Result<Entitlement> Grant(
        Guid userId, string key, int? quantity, IReadOnlyList<int>? grades, DateTimeOffset startsAt, DateTimeOffset? endsAt,
        EntitlementSource source, Guid? sourceId, string? reason, Guid? grantedBy)
    {
        var granted = Entitlement.Grant(userId, key, quantity, grades, startsAt, endsAt, source, sourceId, reason, grantedBy);
        if (granted.IsSuccess)
        {
            entitlements.Add(granted.Value);
        }

        return granted;
    }

    /// <summary>
    /// Uses <paramref name="amount"/> of <paramref name="key"/>, from the current entitlement that ends soonest and
    /// has enough left. Using the same reference again changes nothing, whichever entitlement it was taken from.
    /// </summary>
    public async Task<Result> ConsumeAsync(Guid userId, string key, int amount, string reference, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var current = await entitlements.CurrentAsync(userId, key, now, ct);
        if (current.Any(e => e.Uses.Any(u => u.Reference == reference)))
        {
            return Result.Success();
        }

        var from = current.Where(e => e.IsActiveAt(now) && e.Remaining >= amount)
            .OrderBy(e => e.EndsAt ?? DateTimeOffset.MaxValue).ThenBy(e => e.StartsAt).FirstOrDefault();
        return from is null ? Result.Failure(EntitlementErrors.NoneLeft) : from.Consume(amount, reference, now);
    }

    /// <summary>Gives a use back (e.g. a booking cancelled in time).</summary>
    public async Task ReturnAsync(Guid userId, string key, string reference, CancellationToken ct)
    {
        foreach (var e in await entitlements.CurrentAsync(userId, key, clock.UtcNow, ct))
        {
            e.Return(reference);
        }
    }

    /// <summary>Pauses what a subscription granted while it is suspended.</summary>
    public async Task SuspendFromSourceAsync(Guid sourceId, CancellationToken ct)
    {
        foreach (var e in await entitlements.FromSourceAsync(sourceId, ct))
        {
            e.Suspend(clock.UtcNow);
        }
    }

    public async Task ResumeFromSourceAsync(Guid sourceId, CancellationToken ct)
    {
        foreach (var e in await entitlements.FromSourceAsync(sourceId, ct))
        {
            e.Resume();
        }
    }

    /// <summary>Revokes what a subscription or order item granted (refund, cancellation, suspension).</summary>
    public async Task RevokeFromSourceAsync(Guid sourceId, string reason, Guid? by, CancellationToken ct)
    {
        foreach (var e in await entitlements.FromSourceAsync(sourceId, ct))
        {
            if (e.RevokedAt is null)
            {
                e.Revoke(reason, by, clock.UtcNow);
            }
        }
    }
}

/// <summary>Access checks: does this person hold the key now, for these grades?</summary>
internal sealed class EntitlementChecks(IEntitlementRepository entitlements, IClock clock) : IEntitlements
{
    public async Task<bool> HoldsAsync(Guid userId, string key, IReadOnlyCollection<int>? grades, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        return (await entitlements.CurrentAsync(userId, key, now, cancellationToken)).Any(e => e.IsActiveAt(now) && e.Covers(grades));
    }
}

// ---------------------------------------------------------------- queries

public sealed record GetMyEntitlements : IQuery<IReadOnlyList<EntitlementView>>;

internal sealed class GetMyEntitlementsHandler(IEntitlementRepository entitlements, ICurrentUser user, IClock clock)
    : IQueryHandler<GetMyEntitlements, IReadOnlyList<EntitlementView>>
{
    public async Task<Result<IReadOnlyList<EntitlementView>>> Handle(GetMyEntitlements query, CancellationToken cancellationToken) =>
        Result.Success<IReadOnlyList<EntitlementView>>(
            (await entitlements.ForUserAsync(user.RequiredUserId, cancellationToken)).Select(e => EntitlementView.Of(e, clock.UtcNow)).ToList());
}

public sealed record ListUserEntitlements(Guid UserId) : IQuery<IReadOnlyList<EntitlementView>>;

internal sealed class ListUserEntitlementsHandler(IEntitlementRepository entitlements, IIdentityRepository identity, IClock clock)
    : IQueryHandler<ListUserEntitlements, IReadOnlyList<EntitlementView>>
{
    public async Task<Result<IReadOnlyList<EntitlementView>>> Handle(ListUserEntitlements query, CancellationToken cancellationToken)
    {
        if (await identity.FindUserAsync(query.UserId, cancellationToken) is null)
        {
            return EntitlementErrors.PersonNotFound;
        }

        return Result.Success<IReadOnlyList<EntitlementView>>(
            (await entitlements.ForUserAsync(query.UserId, cancellationToken)).Select(e => EntitlementView.Of(e, clock.UtcNow)).ToList());
    }
}

// ---------------------------------------------------------------- staff grants and revocations

/// <summary>Staff grant access by hand, with a reason (a scholarship, a replacement). Never to themselves.</summary>
[Audited("entitlements.grant")]
public sealed record GrantEntitlement(Guid UserId, string Key, int? Quantity, IReadOnlyList<int>? Grades, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, string Reason)
    : ICommand<EntitlementView>;

internal sealed class GrantEntitlementHandler(EntitlementLedger ledger, IIdentityRepository identity, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<GrantEntitlement, EntitlementView>
{
    public async Task<Result<EntitlementView>> Handle(GrantEntitlement command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        if (command.UserId == me)
        {
            return EntitlementErrors.NotForYourself;
        }

        if (await identity.FindUserAsync(command.UserId, cancellationToken) is null)
        {
            return EntitlementErrors.PersonNotFound;
        }

        var granted = ledger.Grant(
            command.UserId, command.Key, command.Quantity, command.Grades, command.StartsAt ?? clock.UtcNow, command.EndsAt,
            EntitlementSource.Manual, null, command.Reason, me);
        if (granted.IsFailure)
        {
            return granted.Error;
        }

        var e = granted.Value;
        audit.Record("entitlements.grant", nameof(Entitlement), e.Id.ToString(), after: new { e.UserId, e.Key, e.Quantity, e.Grades, e.StartsAt, e.EndsAt, e.Reason });
        return EntitlementView.Of(e, clock.UtcNow);
    }
}

[Audited("entitlements.revoke")]
public sealed record RevokeEntitlement(Guid Id, string Reason) : ICommand<EntitlementView>;

internal sealed class RevokeEntitlementHandler(IEntitlementRepository entitlements, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<RevokeEntitlement, EntitlementView>
{
    public async Task<Result<EntitlementView>> Handle(RevokeEntitlement command, CancellationToken cancellationToken)
    {
        if (await entitlements.FindAsync(command.Id, cancellationToken) is not { } e)
        {
            return EntitlementErrors.NotFound;
        }

        var revoked = e.Revoke(command.Reason, user.RequiredUserId, clock.UtcNow);
        if (revoked.IsFailure)
        {
            return revoked.Error;
        }

        audit.Record("entitlements.revoke", nameof(Entitlement), e.Id.ToString(), null, new { e.UserId, e.Key, e.RevokedReason });
        return EntitlementView.Of(e, clock.UtcNow);
    }
}
