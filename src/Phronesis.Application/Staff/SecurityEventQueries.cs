using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Domain.Identity;

namespace Phronesis.Application.Staff;

/// <summary>Staff Console: sign-ins, lockouts, two-step and password changes, role changes, newest first.</summary>
public sealed record ListSecurityEvents(Guid? UserId, string? Type, int Page = 1, int Size = PageRequest.DefaultSize)
    : IQuery<PagedResult<SecurityEventItem>>;

internal sealed class ListSecurityEventsHandler(IStaffDirectory directory) : IQueryHandler<ListSecurityEvents, PagedResult<SecurityEventItem>>
{
    public async Task<Result<PagedResult<SecurityEventItem>>> Handle(ListSecurityEvents query, CancellationToken cancellationToken)
    {
        // An unknown type matches nothing rather than being ignored, so a typo never shows everything.
        var type = string.IsNullOrWhiteSpace(query.Type) ? null : query.Type.Trim();
        return await directory.ListSecurityEventsAsync(new SecurityEventFilter(query.UserId, type, new PageRequest(query.Page, query.Size)), cancellationToken);
    }
}

/// <summary>Every security event code, for the console's filter.</summary>
public sealed record ListSecurityEventTypes : IQuery<IReadOnlyList<string>>;

internal sealed class ListSecurityEventTypesHandler : IQueryHandler<ListSecurityEventTypes, IReadOnlyList<string>>
{
    public Task<Result<IReadOnlyList<string>>> Handle(ListSecurityEventTypes query, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success(SecurityEventTypes.All));
}
