using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Access;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Access;

public sealed record RoleResponse(
    string Key,
    string Name,
    string Description,
    RoleKind Kind,
    bool RequiresMfa,
    int? MaxHolders,
    int Holders,
    IReadOnlyList<string> Permissions);

public sealed record PermissionResponse(string Code, string Module, string Description, IReadOnlyList<string> Roles);

/// <summary>A stored role with the number of people holding it.</summary>
public sealed record RoleSummary(Role Role, int Holders);

public interface IRoleReadRepository
{
    /// <summary>Every stored role with its holder count (any order; the caller sorts).</summary>
    Task<IReadOnlyList<RoleSummary>> ListWithHoldersAsync(CancellationToken cancellationToken);
}

/// <summary>Staff Console → Roles: every role as stored, with its permissions and holder count.</summary>
public sealed record ListRoles : IQuery<IReadOnlyList<RoleResponse>>;

internal sealed class ListRolesHandler(IRoleReadRepository roles) : IQueryHandler<ListRoles, IReadOnlyList<RoleResponse>>
{
    public async Task<Result<IReadOnlyList<RoleResponse>>> Handle(ListRoles query, CancellationToken cancellationToken)
    {
        var order = Roles.All.Select((r, i) => (r.Key, i)).ToDictionary(x => x.Key, x => x.i, StringComparer.Ordinal);
        IReadOnlyList<RoleResponse> result = (await roles.ListWithHoldersAsync(cancellationToken))
            .OrderBy(s => order.GetValueOrDefault(s.Role.Key, int.MaxValue))
            .ThenBy(s => s.Role.Key, StringComparer.Ordinal)
            .Select(s => new RoleResponse(
                s.Role.Key,
                s.Role.Name,
                s.Role.Description,
                s.Role.Kind,
                s.Role.RequiresMfa,
                s.Role.MaxHolders,
                s.Holders,
                s.Role.Permissions.Select(p => p.PermissionCode).Order(StringComparer.Ordinal).ToList()))
            .ToList();
        return Result.Success(result);
    }
}

/// <summary>Staff Console → Permissions: the catalogue, with the roles that grant each permission.</summary>
public sealed record ListPermissions : IQuery<IReadOnlyList<PermissionResponse>>;

internal sealed class ListPermissionsHandler : IQueryHandler<ListPermissions, IReadOnlyList<PermissionResponse>>
{
    public Task<Result<IReadOnlyList<PermissionResponse>>> Handle(ListPermissions query, CancellationToken cancellationToken)
    {
        IReadOnlyList<PermissionResponse> result = Permissions.Catalogue
            .Select(p => new PermissionResponse(
                p.Code,
                p.Module,
                p.Description,
                Roles.All.Where(r => r.Permissions.Contains(p.Code)).Select(r => r.Key).ToList()))
            .ToList();
        return Task.FromResult(Result.Success(result));
    }
}
