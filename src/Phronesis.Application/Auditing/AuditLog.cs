using System.Text.Json;
using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Auditing;

/// <summary>One detail that was recorded. Lists and groups of values are given as JSON.</summary>
/// <param name="Before">Null when it wasn't set, or only what it became was recorded.</param>
public sealed record AuditChange(string Field, string? Before, string? After);

/// <summary>Something that was done, as the audit trail recorded it.</summary>
/// <param name="ActorId">Null when the platform did it by itself.</param>
/// <param name="TargetType">The kind of record, e.g. <c>Resource</c>; null when the action isn't about one record.</param>
/// <param name="TargetName">The person's name or the resource's title today, where the record is one.</param>
public sealed record AuditEntryView(
    Guid Id, DateTimeOffset OccurredAt, Guid? ActorId, string? ActorName, string Action, string? TargetType, string? TargetId, string? TargetName,
    IReadOnlyList<AuditChange> Changes);

/// <param name="CorrelationId">The same id is in the server logs, to follow one request.</param>
public sealed record AuditEntryDetail(AuditEntryView Entry, string? ActorEmail, string? IpAddress, string? CorrelationId);

/// <summary>What the audit trail can be searched by: the actions and kinds of record it holds.</summary>
/// <param name="Areas">The first part of the actions, e.g. <c>payments</c> for <c>payments.confirm</c>.</param>
public sealed record AuditFilterOptions(IReadOnlyList<string> Areas, IReadOnlyList<string> Actions, IReadOnlyList<string> TargetTypes);

/// <summary>A record whose history is wanted.</summary>
public sealed record AuditSubject(string Type, string Id);

public sealed record AuditFilter(
    Guid? ActorId, string? Area, string? Action, string? TargetType, string? TargetId, DateTimeOffset? From, DateTimeOffset? Before, PageRequest Page);

/// <summary>An entry as stored, with the names looked up.</summary>
public sealed record AuditRecord(
    Guid Id, DateTimeOffset OccurredAt, Guid? ActorId, string? ActorName, string? ActorEmail, string Action, string? TargetType, string? TargetId, string? TargetName,
    string? Before, string? After, string? IpAddress, string? CorrelationId);

/// <summary>Reads the audit trail. Nothing here, or anywhere else, changes or removes an entry.</summary>
public interface IAuditReader
{
    /// <summary>Newest first.</summary>
    Task<PagedResult<AuditRecord>> SearchAsync(AuditFilter filter, CancellationToken cancellationToken);

    Task<AuditRecord?> FindAsync(Guid id, CancellationToken cancellationToken);

    Task<(IReadOnlyList<string> Actions, IReadOnlyList<string> TargetTypes)> OptionsAsync(CancellationToken cancellationToken);

    /// <summary>Everything about any of these records, newest first.</summary>
    Task<PagedResult<AuditRecord>> HistoryAsync(IReadOnlyList<AuditSubject> subjects, PageRequest page, CancellationToken cancellationToken);

    /// <summary>The teacher's standing, applications and documents; null when there is no such teacher.</summary>
    Task<IReadOnlyList<AuditSubject>?> TeacherAsync(Guid teacherUserId, CancellationToken cancellationToken);

    Task<bool> ResourceExistsAsync(Guid resourceId, CancellationToken cancellationToken);

    /// <summary>The payment, its order, the order's other payments and any marking scheme it buys; null when there is no such payment.</summary>
    Task<IReadOnlyList<AuditSubject>?> PaymentAsync(Guid paymentId, CancellationToken cancellationToken);
}

internal static class AuditViews
{
    public static AuditEntryView Of(AuditRecord r) =>
        new(r.Id, r.OccurredAt, r.ActorId, r.ActorName, r.Action, r.TargetType, r.TargetId, r.TargetName, Changes(r.Before, r.After));

    public static PagedResult<AuditEntryView> Of(PagedResult<AuditRecord> page) => new(page.Items.Select(Of).ToList(), page.Page, page.Size, page.TotalItems);

    /// <summary>The recorded details side by side. With both sides recorded, what stayed the same is left out.</summary>
    public static IReadOnlyList<AuditChange> Changes(string? before, string? after)
    {
        var (was, became) = (Fields(before), Fields(after));
        return became.Keys.Concat(was.Keys.Where(k => !became.ContainsKey(k)))
            .Select(k => new AuditChange(k, was.GetValueOrDefault(k), became.GetValueOrDefault(k)))
            .Where(c => c.Before != c.After)
            .ToList();
    }

    private static Dictionary<string, string?> Fields(string? snapshot)
    {
        if (snapshot is null)
        {
            return [];
        }

        using var json = JsonDocument.Parse(snapshot);
        return json.RootElement.ValueKind == JsonValueKind.Object
            ? json.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => Text(p.Value), StringComparer.Ordinal)
            : new Dictionary<string, string?>(StringComparer.Ordinal) { ["value"] = Text(json.RootElement) };
    }

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        _ => value.GetRawText(),
    };
}

// ---------------------------------------------------------------- search

/// <param name="From">The first day, in Nairobi.</param>
/// <param name="To">The last day, in Nairobi.</param>
public sealed record SearchAuditLog(
    Guid? ActorId, string? Area, string? Action, string? TargetType, string? TargetId, DateOnly? From, DateOnly? To, int Page = 1, int Size = PageRequest.DefaultSize)
    : IQuery<PagedResult<AuditEntryView>>;

internal sealed class SearchAuditLogValidator : AbstractValidator<SearchAuditLog>
{
    public SearchAuditLogValidator() =>
        RuleFor(q => q.To).Must((q, to) => q.From is not { } from || to is not { } last || from <= last).WithMessage("The last day can't be before the first.");
}

internal sealed class SearchAuditLogHandler(IAuditReader audit) : IQueryHandler<SearchAuditLog, PagedResult<AuditEntryView>>
{
    public async Task<Result<PagedResult<AuditEntryView>>> Handle(SearchAuditLog query, CancellationToken cancellationToken)
    {
        // An unknown action or kind of record matches nothing rather than being ignored, so a typo never shows everything.
        var filter = new AuditFilter(
            query.ActorId, Clean(query.Area), Clean(query.Action), Clean(query.TargetType), Clean(query.TargetId),
            query.From is { } from ? NairobiTime.At(from, TimeOnly.MinValue) : null,
            query.To is { } to && to < DateOnly.MaxValue ? NairobiTime.At(to.AddDays(1), TimeOnly.MinValue) : null,
            new PageRequest(query.Page, query.Size));
        return AuditViews.Of(await audit.SearchAsync(filter, cancellationToken));
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record GetAuditFilterOptions : IQuery<AuditFilterOptions>;

internal sealed class GetAuditFilterOptionsHandler(IAuditReader audit) : IQueryHandler<GetAuditFilterOptions, AuditFilterOptions>
{
    public async Task<Result<AuditFilterOptions>> Handle(GetAuditFilterOptions query, CancellationToken cancellationToken)
    {
        var (actions, types) = await audit.OptionsAsync(cancellationToken);
        return new AuditFilterOptions(
            actions.Select(a => a.Split('.')[0]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            actions.Order(StringComparer.Ordinal).ToList(), types.Order(StringComparer.Ordinal).ToList());
    }
}

public sealed record GetAuditEntry(Guid Id) : IQuery<AuditEntryDetail>;

internal sealed class GetAuditEntryHandler(IAuditReader audit) : IQueryHandler<GetAuditEntry, AuditEntryDetail>
{
    public async Task<Result<AuditEntryDetail>> Handle(GetAuditEntry query, CancellationToken cancellationToken) =>
        await audit.FindAsync(query.Id, cancellationToken) is { } r
            ? new AuditEntryDetail(AuditViews.Of(r), r.ActorEmail, r.IpAddress, r.CorrelationId)
            : Error.NotFound("audit.entry_not_found", "There is no such entry in the audit trail.");
}

// ---------------------------------------------------------------- the history of one record

/// <summary>
/// What was done about a teacher: their application, documents, agreement and standing. Suspensions and role changes
/// to their account are included for those who may see accounts.
/// </summary>
public sealed record GetTeacherHistory(Guid TeacherUserId, int Page = 1, int Size = PageRequest.DefaultSize) : IQuery<PagedResult<AuditEntryView>>;

internal sealed class GetTeacherHistoryHandler(IAuditReader audit, ICurrentUser user) : IQueryHandler<GetTeacherHistory, PagedResult<AuditEntryView>>
{
    public async Task<Result<PagedResult<AuditEntryView>>> Handle(GetTeacherHistory query, CancellationToken cancellationToken)
    {
        if (await audit.TeacherAsync(query.TeacherUserId, cancellationToken) is not { } subjects)
        {
            return Error.NotFound("audit.teacher_not_found", "There is no such teacher.");
        }

        if (user.HasPermission(Permissions.Users.View))
        {
            subjects = [.. subjects, new AuditSubject(nameof(Domain.Identity.User), query.TeacherUserId.ToString())];
        }

        return AuditViews.Of(await audit.HistoryAsync(subjects, new PageRequest(query.Page, query.Size), cancellationToken));
    }
}

/// <summary>What was done to a resource: edits, reviews, rights, publishing.</summary>
public sealed record GetResourceHistory(Guid ResourceId, int Page = 1, int Size = PageRequest.DefaultSize) : IQuery<PagedResult<AuditEntryView>>;

internal sealed class GetResourceHistoryHandler(IAuditReader audit) : IQueryHandler<GetResourceHistory, PagedResult<AuditEntryView>>
{
    public async Task<Result<PagedResult<AuditEntryView>>> Handle(GetResourceHistory query, CancellationToken cancellationToken) =>
        await audit.ResourceExistsAsync(query.ResourceId, cancellationToken)
            ? AuditViews.Of(await audit.HistoryAsync(
                [new AuditSubject("Resource", query.ResourceId.ToString())], new PageRequest(query.Page, query.Size), cancellationToken))
            : Error.NotFound("audit.resource_not_found", "There is no such resource.");
}

/// <summary>What was done about a payment, with the order it is for: placed, submitted, checked, refunded or cancelled.</summary>
public sealed record GetPaymentHistory(Guid PaymentId, int Page = 1, int Size = PageRequest.DefaultSize) : IQuery<PagedResult<AuditEntryView>>;

internal sealed class GetPaymentHistoryHandler(IAuditReader audit) : IQueryHandler<GetPaymentHistory, PagedResult<AuditEntryView>>
{
    public async Task<Result<PagedResult<AuditEntryView>>> Handle(GetPaymentHistory query, CancellationToken cancellationToken) =>
        await audit.PaymentAsync(query.PaymentId, cancellationToken) is { } subjects
            ? AuditViews.Of(await audit.HistoryAsync(subjects, new PageRequest(query.Page, query.Size), cancellationToken))
            : Error.NotFound("audit.payment_not_found", "There is no such payment.");
}
