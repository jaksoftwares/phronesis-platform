using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Safeguarding;
using Phronesis.Application.Support;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;
using Phronesis.Domain.Safeguarding;

namespace Phronesis.Application.Content;

/// <summary>Reads resources that were taken down.</summary>
public interface ITakedownReader
{
    /// <summary>Newest first; only those still to be decided when <paramref name="pendingOnly"/>.</summary>
    Task<PagedResult<Resource>> ListAsync(bool pendingOnly, PageRequest page, CancellationToken cancellationToken);
}

/// <param name="Final">Withdrawn for good, so it can't be restored.</param>
public sealed record TakedownView(
    Guid ResourceId, string Reference, string Title, ResourceType Type, Guid AuthorUserId, string AuthorName, DateTimeOffset TakenDownAt, string TakenDownBy, string Reason, bool Final)
{
    internal static TakedownView Of(Resource r, IReadOnlyDictionary<Guid, SupportPerson> people)
    {
        string Name(Guid id) => people.GetValueOrDefault(id)?.Name ?? "Former user";
        var takedown = r.TakedownDetails!;
        return new TakedownView(r.Id, r.Reference, r.Title, r.Type, r.AuthorUserId, Name(r.AuthorUserId), takedown.At, Name(takedown.By), takedown.Reason, takedown.Final);
    }
}

public sealed record ListTakedowns(bool PendingOnly, int Page, int Size) : IQuery<PagedResult<TakedownView>>;

internal sealed class ListTakedownsHandler(ITakedownReader reader, ISupportDirectory directory) : IQueryHandler<ListTakedowns, PagedResult<TakedownView>>
{
    public async Task<Result<PagedResult<TakedownView>>> Handle(ListTakedowns query, CancellationToken cancellationToken)
    {
        var page = await reader.ListAsync(query.PendingOnly, new PageRequest(query.Page, query.Size), cancellationToken);
        var people = await directory.PeopleAsync(page.Items.SelectMany(r => new[] { r.AuthorUserId, r.TakedownDetails!.By }).Distinct().ToList(), cancellationToken);
        return new PagedResult<TakedownView>(page.Items.Select(r => TakedownView.Of(r, people)).ToList(), page.Page, page.Size, page.TotalItems);
    }
}

/// <summary>Hides a published resource from everyone at once, people who bought it included, while staff look into it.</summary>
/// <param name="Reason">The author reads it.</param>
/// <param name="ConcernId">The concern it is made for; it goes on that concern's record.</param>
[Audited("content.take_down")]
public sealed record TakeDownResource(Guid Id, string Reason, Guid? ConcernId) : ICommand<TakedownView>;

internal sealed class TakeDownResourceValidator : AbstractValidator<TakeDownResource>
{
    public TakeDownResourceValidator() =>
        RuleFor(c => c.Reason).Must(t => t?.Trim().Length is > 0 and <= ResourceTakedown.MaxReasonLength)
            .WithMessage($"Say why, in up to {ResourceTakedown.MaxReasonLength} characters. The author reads this.");
}

internal sealed class TakeDownResourceHandler(IResourceRepository resources, ConcernDesk desk, ISupportDirectory directory, IAuditTrail audit, IClock clock)
    : ICommandHandler<TakeDownResource, TakedownView>
{
    public async Task<Result<TakedownView>> Handle(TakeDownResource command, CancellationToken cancellationToken)
    {
        if (await resources.FindAsync(command.Id, cancellationToken) is not { PublishedVersion: not null } resource)
        {
            return ContentErrors.NotFound;
        }

        Concern? concern = null;
        if (command.ConcernId is { } concernId && (concern = await desk.FindAsync(concernId, cancellationToken)) is null)
        {
            return ConcernErrors.NotFound;
        }

        var now = clock.UtcNow;
        var before = new { resource.Status };
        var done = resource.TakeDown(command.Reason, desk.Me, now);
        if (done.IsFailure)
        {
            return done.Error!;
        }

        concern?.NoteAction($"Took down {resource.Reference}, {resource.Title}. Reason given: {command.Reason.Trim()}", desk.Me, now);
        audit.Record("content.take_down", nameof(Resource), resource.Id.ToString(), before, new { resource.Status, resource.TakedownDetails!.Reason });
        return TakedownView.Of(resource, await directory.PeopleAsync([resource.AuthorUserId, desk.Me], cancellationToken));
    }
}

public enum TakedownDecision
{
    /// <summary>Back to how it was.</summary>
    Restore = 1,

    /// <summary>It never comes back.</summary>
    Withdraw,
}

[Audited("content.takedown_decide")]
public sealed record DecideTakedown(Guid Id, TakedownDecision Decision) : ICommand<Unit>;

internal sealed class DecideTakedownHandler(IResourceRepository resources, ConcernDesk desk, IAuditTrail audit, IClock clock) : ICommandHandler<DecideTakedown, Unit>
{
    public async Task<Result<Unit>> Handle(DecideTakedown command, CancellationToken cancellationToken)
    {
        // Nobody decides on their own work.
        if (await resources.FindAsync(command.Id, cancellationToken) is not { TakenDownAt: not null } resource || resource.IsWorkedOnBy(desk.Me))
        {
            return ContentErrors.NotFound;
        }

        var before = new { resource.Status };
        var done = command.Decision == TakedownDecision.Restore ? resource.Restore(clock.UtcNow) : resource.WithdrawForGood(clock.UtcNow);
        if (done.IsFailure)
        {
            return done.Error!;
        }

        audit.Record("content.takedown_decide", nameof(Resource), resource.Id.ToString(), before, new { resource.Status, command.Decision });
        return Unit.Value;
    }
}
