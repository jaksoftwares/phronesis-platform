using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Identity;
using Phronesis.Application.People;
using Phronesis.Application.Staff;
using Phronesis.Application.Support;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;
using Phronesis.Domain.Identity;
using Phronesis.Domain.People;
using Phronesis.Domain.Safeguarding;

namespace Phronesis.Application.Safeguarding;

// ---------------------------------------------------------------- restrictions

/// <param name="EndsAt">Null until staff lift it.</param>
public sealed record MyRestrictionView(RestrictionKind Kind, string Reason, DateTimeOffset StartsAt, DateTimeOffset? EndsAt);

public sealed record RestrictionView(
    Guid Id, Guid UserId, string PersonName, RestrictionKind Kind, string Reason, Guid? ConcernId, string ImposedBy, DateTimeOffset StartsAt, DateTimeOffset? EndsAt,
    bool Active, DateTimeOffset? LiftedAt, string? LiftedBy)
{
    internal static RestrictionView Of(Restriction r, IReadOnlyDictionary<Guid, SupportPerson> people, DateTimeOffset now)
    {
        string Name(Guid id) => people.GetValueOrDefault(id)?.Name ?? "Former user";
        return new RestrictionView(
            r.Id, r.UserId, Name(r.UserId), r.Kind, r.Reason, r.ConcernId, Name(r.ImposedByUserId), r.StartsAt, r.EndsAt, r.IsActiveAt(now), r.LiftedAt,
            r.LiftedByUserId is { } by ? Name(by) : null);
    }

    internal static async Task<RestrictionView> OfAsync(Restriction r, ISupportDirectory directory, DateTimeOffset now, CancellationToken ct) =>
        Of(r, await directory.PeopleAsync(new[] { r.UserId, r.ImposedByUserId, r.LiftedByUserId ?? r.ImposedByUserId }.Distinct().ToList(), ct), now);
}

/// <summary>What the signed-in person can't do for now, and why.</summary>
public sealed record ListMyRestrictions : IQuery<IReadOnlyList<MyRestrictionView>>;

internal sealed class ListMyRestrictionsHandler(ISafeguardingRepository repository, ICurrentUser user, IClock clock)
    : IQueryHandler<ListMyRestrictions, IReadOnlyList<MyRestrictionView>>
{
    public async Task<Result<IReadOnlyList<MyRestrictionView>>> Handle(ListMyRestrictions query, CancellationToken cancellationToken) =>
        Result.Success<IReadOnlyList<MyRestrictionView>>((await repository.ActiveRestrictionsAsync(user.RequiredUserId, clock.UtcNow, cancellationToken))
            .Select(r => new MyRestrictionView(r.Kind, r.Reason, r.StartsAt, r.EndsAt)).ToList());
}

public sealed record ListRestrictions(Guid? UserId, bool ActiveOnly, int Page, int Size) : IQuery<PagedResult<RestrictionView>>;

internal sealed class ListRestrictionsHandler(ISafeguardingRepository repository, ISupportDirectory directory, ICurrentUser user, IClock clock)
    : IQueryHandler<ListRestrictions, PagedResult<RestrictionView>>
{
    public async Task<Result<PagedResult<RestrictionView>>> Handle(ListRestrictions query, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var page = await repository.RestrictionsAsync(query.UserId, query.ActiveOnly, user.RequiredUserId, now, new PageRequest(query.Page, query.Size), cancellationToken);
        var people = await directory.PeopleAsync(
            page.Items.SelectMany(r => new Guid?[] { r.UserId, r.ImposedByUserId, r.LiftedByUserId }).OfType<Guid>().Distinct().ToList(), cancellationToken);
        return new PagedResult<RestrictionView>(page.Items.Select(r => RestrictionView.Of(r, people, now)).ToList(), page.Page, page.Size, page.TotalItems);
    }
}

/// <summary>Stops someone from booking, teaching, asking in classes or publishing, until a time or until it is lifted. They are told why.</summary>
/// <param name="ConcernId">The concern it is made for; it goes on that concern's record.</param>
[Audited("safeguarding.restrict")]
public sealed record RestrictUser(Guid UserId, RestrictionKind Kind, string Reason, DateTimeOffset? EndsAt, Guid? ConcernId) : ICommand<RestrictionView>;

internal sealed class RestrictUserValidator : AbstractValidator<RestrictUser>
{
    public RestrictUserValidator(IClock clock)
    {
        RuleFor(c => c.Kind).IsInEnum().WithMessage("Choose what they can't do.");
        RuleFor(c => c.Reason).Must(t => t?.Trim().Length is > 0 and <= Restriction.MaxReasonLength)
            .WithMessage($"Say why, in up to {Restriction.MaxReasonLength} characters. The person reads this.");
        RuleFor(c => c.EndsAt).Must(at => at is null || at > clock.UtcNow).WithMessage("Choose a time still to come, or leave it out.");
    }
}

internal sealed class RestrictUserHandler(
    ISafeguardingRepository repository, ConcernDesk desk, IIdentityRepository identity, IRoleAssignmentRepository assignments, ISupportDirectory directory,
    ICurrentUser user, IAuditTrail audit, IClock clock) : ICommandHandler<RestrictUser, RestrictionView>
{
    public async Task<Result<RestrictionView>> Handle(RestrictUser command, CancellationToken cancellationToken)
    {
        if (await identity.FindUserAsync(command.UserId, cancellationToken) is not { } person)
        {
            return UserAdminErrors.NotFound;
        }

        var roles = (await assignments.ForUserAsync(person.Id, cancellationToken)).Select(r => r.RoleKey).ToList();
        if (StaffAccessPolicy.CanActOnAccount(StaffActor.From(user), person.Id, roles) is { } refused)
        {
            return refused;
        }

        Concern? concern = null;
        if (command.ConcernId is { } concernId && (concern = await desk.FindAsync(concernId, cancellationToken)) is null)
        {
            return ConcernErrors.NotFound;
        }

        var now = clock.UtcNow;
        if ((await repository.ActiveRestrictionsAsync(person.Id, now, cancellationToken)).Any(r => r.Kind == command.Kind))
        {
            return Error.Conflict("safeguarding.already_restricted", "They already have this restriction. Lift it first to change it.");
        }

        var restriction = Restriction.Impose(person.Id, command.Kind, command.Reason, concern?.Id, desk.Me, now, command.EndsAt);
        repository.Add(restriction);
        concern?.NoteAction($"{person.DisplayName} can't {RestrictionWords.Of(command.Kind)}. Reason given: {restriction.Reason}", desk.Me, now);
        audit.Record("safeguarding.restrict", nameof(User), person.Id.ToString(), after: new { restriction.Kind, restriction.Reason, restriction.EndsAt });
        return await RestrictionView.OfAsync(restriction, directory, now, cancellationToken);
    }
}

[Audited("safeguarding.restriction_lift")]
public sealed record LiftRestriction(Guid Id) : ICommand<RestrictionView>;

internal sealed class LiftRestrictionHandler(
    ISafeguardingRepository repository, ConcernDesk desk, IRoleAssignmentRepository assignments, ISupportDirectory directory, ICurrentUser user, IAuditTrail audit, IClock clock)
    : ICommandHandler<LiftRestriction, RestrictionView>
{
    public async Task<Result<RestrictionView>> Handle(LiftRestriction command, CancellationToken cancellationToken)
    {
        // Nobody sees or lifts their own here.
        if (await repository.FindRestrictionAsync(command.Id, cancellationToken) is not { } restriction || restriction.UserId == desk.Me)
        {
            return Error.NotFound("safeguarding.restriction_not_found", "There is no such restriction.");
        }

        var roles = (await assignments.ForUserAsync(restriction.UserId, cancellationToken)).Select(r => r.RoleKey).ToList();
        if (StaffAccessPolicy.CanActOnAccount(StaffActor.From(user), restriction.UserId, roles) is { } refused)
        {
            return refused;
        }

        var now = clock.UtcNow;
        var lifted = restriction.Lift(desk.Me, now);
        if (lifted.IsFailure)
        {
            return lifted.Error!;
        }

        if (restriction.ConcernId is { } concernId && await desk.FindAsync(concernId, cancellationToken) is { } concern)
        {
            concern.NoteAction($"Restriction lifted: they can {RestrictionWords.Of(restriction.Kind)} again.", desk.Me, now);
        }

        audit.Record("safeguarding.restriction_lift", nameof(User), restriction.UserId.ToString(), after: new { restriction.Kind, restriction.LiftedAt });
        return await RestrictionView.OfAsync(restriction, directory, now, cancellationToken);
    }
}

// ---------------------------------------------------------------- blocked teachers

/// <param name="CanRemove">False for a learner under 18 when a guardian set it.</param>
public sealed record BlockedTeacherView(Guid Id, string LearnerName, Guid TeacherUserId, string TeacherName, DateTimeOffset BlockedAt, bool CanRemove);

/// <summary>Who may block a teacher for a learner: the learner, or a guardian linked to them.</summary>
internal sealed class TeacherBlocks(IPeopleRepository people, IGuardianLinkRepository links, ICurrentUser user, IClock clock)
{
    public Guid Me => user.RequiredUserId;

    /// <param name="learnerId">The learner's profile, for a guardian; null for the learner themselves.</param>
    public async Task<LearnerProfile?> LearnerAsync(Guid? learnerId, CancellationToken ct)
    {
        if (learnerId is not { } id)
        {
            return await people.FindLearnerByUserAsync(Me, ct);
        }

        return await links.FindLearnerAsync(id, ct) is { } learner && (learner.UserId == Me || await links.ActiveLinkExistsAsync(learner.Id, Me, ct)) ? learner : null;
    }

    /// <summary>
    /// Whoever set it may take it back. So may a learner who is an adult, and a guardian of one who isn't: a learner under
    /// 18 can't undo a guardian's block.
    /// </summary>
    public async Task<(bool Sees, bool CanRemove)> StandingAsync(TeacherBlock block, CancellationToken ct)
    {
        if (await people.FindLearnerByUserAsync(block.LearnerUserId, ct) is not { } learner)
        {
            return (false, false);
        }

        var minor = learner.IsMinorOn(NairobiTime.DateOf(clock.UtcNow));
        var mine = block.BlockedByUserId == Me;
        if (block.LearnerUserId == Me)
        {
            return (true, mine || !minor);
        }

        return await links.ActiveLinkExistsAsync(learner.Id, Me, ct) ? (true, mine || minor) : (false, false);
    }
}

/// <summary>The teachers blocked for the signed-in learner, and for learners linked to them.</summary>
public sealed record ListBlockedTeachers : IQuery<IReadOnlyList<BlockedTeacherView>>;

internal sealed class ListBlockedTeachersHandler(ISafeguardingRepository repository, TeacherBlocks blocks, ISupportDirectory directory)
    : IQueryHandler<ListBlockedTeachers, IReadOnlyList<BlockedTeacherView>>
{
    public async Task<Result<IReadOnlyList<BlockedTeacherView>>> Handle(ListBlockedTeachers query, CancellationToken cancellationToken)
    {
        var found = await repository.BlocksSeenByAsync(blocks.Me, cancellationToken);
        var people = await directory.PeopleAsync(found.SelectMany(b => new[] { b.LearnerUserId, b.TeacherUserId }).Distinct().ToList(), cancellationToken);
        var views = new List<BlockedTeacherView>();
        foreach (var block in found)
        {
            views.Add(View(block, people, (await blocks.StandingAsync(block, cancellationToken)).CanRemove));
        }

        return views;
    }

    internal static BlockedTeacherView View(TeacherBlock b, IReadOnlyDictionary<Guid, SupportPerson> people, bool canRemove) =>
        new(b.Id, people.GetValueOrDefault(b.LearnerUserId)?.Name ?? "Former user", b.TeacherUserId, people.GetValueOrDefault(b.TeacherUserId)?.Name ?? "Former user",
            b.BlockedAt, canRemove);
}

/// <summary>Stops new classes between a teacher and the learner. The teacher isn't told; classes already confirmed stay.</summary>
/// <param name="LearnerId">For a guardian, which linked learner.</param>
[Audited("safeguarding.teacher_block")]
public sealed record BlockTeacher(Guid TeacherUserId, Guid? LearnerId) : ICommand<BlockedTeacherView>;

internal sealed class BlockTeacherHandler(
    ISafeguardingRepository repository, TeacherBlocks blocks, ITeacherRepository teachers, ISupportDirectory directory, IAuditTrail audit, IClock clock)
    : ICommandHandler<BlockTeacher, BlockedTeacherView>
{
    public async Task<Result<BlockedTeacherView>> Handle(BlockTeacher command, CancellationToken cancellationToken)
    {
        if (await blocks.LearnerAsync(command.LearnerId, cancellationToken) is not { } learner)
        {
            return Error.NotFound("safeguarding.no_learner", "Only a learner, or a guardian linked to them, can block a teacher.");
        }

        if (await teachers.FindProfileByUserAsync(command.TeacherUserId, cancellationToken) is null)
        {
            return Error.NotFound("safeguarding.no_teacher", "There is no such teacher.");
        }

        var block = await repository.FindBlockAsync(learner.UserId, command.TeacherUserId, cancellationToken);
        if (block is null)
        {
            block = TeacherBlock.Create(learner.UserId, command.TeacherUserId, blocks.Me, clock.UtcNow);
            repository.Add(block);
            audit.Record("safeguarding.teacher_block", nameof(TeacherBlock), block.Id.ToString(), after: new { block.LearnerUserId, block.TeacherUserId });
        }

        var people = await directory.PeopleAsync([learner.UserId, command.TeacherUserId], cancellationToken);
        return ListBlockedTeachersHandler.View(block, people, (await blocks.StandingAsync(block, cancellationToken)).CanRemove);
    }
}

[Audited("safeguarding.teacher_unblock")]
public sealed record UnblockTeacher(Guid Id) : ICommand<Unit>;

internal sealed class UnblockTeacherHandler(ISafeguardingRepository repository, TeacherBlocks blocks, IAuditTrail audit) : ICommandHandler<UnblockTeacher, Unit>
{
    public async Task<Result<Unit>> Handle(UnblockTeacher command, CancellationToken cancellationToken)
    {
        if (await repository.FindBlockAsync(command.Id, cancellationToken) is not { } block
            || await blocks.StandingAsync(block, cancellationToken) is not (true, var canRemove))
        {
            return Error.NotFound("safeguarding.block_not_found", "There is no such block.");
        }

        if (!canRemove)
        {
            return Error.Conflict("safeguarding.guardians_block", "Only whoever blocked this teacher can undo it. Talk to them about it.");
        }

        repository.Remove(block);
        audit.Record("safeguarding.teacher_unblock", nameof(TeacherBlock), block.Id.ToString(), before: new { block.LearnerUserId, block.TeacherUserId });
        return Unit.Value;
    }
}
