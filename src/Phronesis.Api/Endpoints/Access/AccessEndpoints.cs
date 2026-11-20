using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Access;
using Phronesis.Application.Authorization;

namespace Phronesis.Api.Endpoints.Access;

internal sealed class AccessEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var admin = api.MapGroup("/admin")
            .WithTags("Access")
            .RequirePermission(Permissions.Roles.View);

        admin.MapGet("/roles", async (IQueryHandler<ListRoles, IReadOnlyList<RoleResponse>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListRoles(), ct)).ToOk())
            .WithName("ListRoles")
            .WithSummary("Every role with its permissions and number of holders")
            .Produces<IReadOnlyList<RoleResponse>>();

        admin.MapGet("/permissions", async (IQueryHandler<ListPermissions, IReadOnlyList<PermissionResponse>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListPermissions(), ct)).ToOk())
            .WithName("ListPermissions")
            .WithSummary("The permission catalogue with the roles that grant each permission")
            .Produces<IReadOnlyList<PermissionResponse>>();
    }
}
