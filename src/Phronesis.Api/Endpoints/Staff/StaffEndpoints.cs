using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Api.Security;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Staff;
using Phronesis.Domain.Common;
using Phronesis.Domain.Identity;

namespace Phronesis.Api.Endpoints.Staff;

public sealed record SuspendUserRequest(string Reason);

public sealed record AssignRoleRequest(string Role);

public sealed record DepartmentRequest(string Name);

public sealed record UpdateStaffProfileRequest(Guid? DepartmentId, string? JobTitle);

public sealed record InvitationTokenRequest(string Token);

public sealed record AcceptInvitationRequest(string Token, string Password);

/// <summary>Staff Console: people, staff, departments and invitations. Separation of duties is enforced in the use cases.</summary>
internal sealed class StaffEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        MapUsers(api.MapGroup("/admin/users").WithTags("Staff Console: users"));
        MapStaff(api.MapGroup("/admin").WithTags("Staff Console: staff").RequirePermission(Permissions.Staff.Manage));

        var events = api.MapGroup("/admin/security-events").WithTags("Staff Console: security").RequirePermission(Permissions.Security.ViewEvents);

        events.MapGet("/", async (Guid? userId, string? type, int? page, int? size, IQueryHandler<ListSecurityEvents, PagedResult<SecurityEventItem>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListSecurityEvents(userId, type, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListSecurityEvents")
            .WithSummary("Security events, newest first; filter by person and event type")
            .Produces<PageEnvelope<SecurityEventItem>>();

        events.MapGet("/types", async (IQueryHandler<ListSecurityEventTypes, IReadOnlyList<string>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListSecurityEventTypes(), ct)).ToOk())
            .WithName("ListSecurityEventTypes")
            .WithSummary("Every security event code")
            .Produces<IReadOnlyList<string>>();

        // The invited person, before they have an account. The emailed token is the credential.
        var invitation = api.MapGroup("/auth/invitation").WithTags("Authentication").AllowAnonymous().RequireRateLimiting(RateLimits.Auth);

        invitation.MapPost("/", async (InvitationTokenRequest body, IQueryHandler<PreviewInvitation, InvitationPreview> handler, CancellationToken ct) =>
                (await handler.Handle(new PreviewInvitation(body.Token), ct)).ToOk())
            .WithName("PreviewInvitation")
            .WithSummary("Who a staff invitation is for and the roles it brings")
            .Produces<InvitationPreview>()
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        invitation.MapPost("/accept", async (AcceptInvitationRequest body, ICommandHandler<AcceptInvitation, InvitationAccepted> handler, CancellationToken ct) =>
                (await handler.Handle(new AcceptInvitation(body.Token, body.Password), ct)).ToOk())
            .WithName("AcceptInvitation")
            .WithSummary("Accept a staff invitation by choosing a password; two-step verification is set up at first sign-in")
            .Produces<InvitationAccepted>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
    }

    private static void MapUsers(RouteGroupBuilder users)
    {
        users.MapGet("/", async (string? search, AccountStatus? status, bool? staff, int? page, int? size, IQueryHandler<ListUsers, PagedResult<UserListItem>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListUsers(search, status, staff, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .RequirePermission(Permissions.Users.View)
            .WithName("ListUsers")
            .WithSummary("Find people by name or email; filter by account status and staff or member")
            .Produces<PageEnvelope<UserListItem>>();

        users.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetUser, UserDetailResponse> handler, CancellationToken ct) =>
                (await handler.Handle(new GetUser(id), ct)).ToOk())
            .RequirePermission(Permissions.Users.View)
            .WithName("GetUser")
            .WithSummary("One account: status, roles, staff details, and what you may do to it")
            .Produces<UserDetailResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        users.MapPost("/{id:guid}/suspend", async (Guid id, SuspendUserRequest body, ICommandHandler<SuspendUser, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new SuspendUser(id, body.Reason), ct)).ToNoContent())
            .RequirePermission(Permissions.Users.Suspend)
            .WithName("SuspendUser")
            .WithSummary("Suspend an account with a reason; it is signed out everywhere (audited)")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        users.MapPost("/{id:guid}/reactivate", async (Guid id, ICommandHandler<ReactivateUser, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new ReactivateUser(id), ct)).ToNoContent())
            .RequirePermission(Permissions.Users.Suspend)
            .WithName("ReactivateUser")
            .WithSummary("Reactivate a suspended account (audited)")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        users.MapPost("/{id:guid}/roles", async (Guid id, AssignRoleRequest body, ICommandHandler<AssignRole, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new AssignRole(id, body.Role), ct)).ToNoContent())
            .RequirePermission(Permissions.Roles.Assign)
            .WithName("AssignRole")
            .WithSummary("Give a staff member a staff role (separation of duties applies; audited)")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        users.MapDelete("/{id:guid}/roles/{role}", async (Guid id, string role, ICommandHandler<RemoveRole, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new RemoveRole(id, role), ct)).ToNoContent())
            .RequirePermission(Permissions.Roles.Assign)
            .WithName("RemoveRole")
            .WithSummary("Take a staff role away; the person is signed out everywhere (audited)")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        users.MapPost("/{id:guid}/two-step/reset", async (Guid id, ICommandHandler<ResetTwoStep, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new ResetTwoStep(id), ct)).ToNoContent())
            .RequirePermission(Permissions.Security.ResetMfa)
            .WithName("ResetTwoStep")
            .WithSummary("Clear someone's authenticator app so they set it up again; signs them out (audited)")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static void MapStaff(RouteGroupBuilder admin)
    {
        admin.MapGet("/departments", async (IQueryHandler<ListDepartments, IReadOnlyList<DepartmentItem>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListDepartments(), ct)).ToOk())
            .WithName("ListDepartments")
            .WithSummary("Departments with how many staff are in each")
            .Produces<IReadOnlyList<DepartmentItem>>();

        admin.MapPost("/departments", async (DepartmentRequest body, ICommandHandler<CreateDepartment, DepartmentItem> handler, CancellationToken ct) =>
                (await handler.Handle(new CreateDepartment(body.Name), ct)).ToCreated(d => $"/api/v1/admin/departments/{d.Id}"))
            .WithName("CreateDepartment")
            .WithSummary("Add a department (audited)")
            .Produces<DepartmentItem>(StatusCodes.Status201Created)
            .ProducesValidationProblem();

        admin.MapPatch("/departments/{id:guid}", async (Guid id, DepartmentRequest body, ICommandHandler<RenameDepartment, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new RenameDepartment(id, body.Name), ct)).ToNoContent())
            .WithName("RenameDepartment")
            .WithSummary("Rename a department (audited)")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapGet("/staff", async (IQueryHandler<ListStaff, IReadOnlyList<StaffMemberItem>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListStaff(), ct)).ToOk())
            .WithName("ListStaff")
            .WithSummary("Every member of staff with department, job title, roles and two-step status")
            .Produces<IReadOnlyList<StaffMemberItem>>();

        admin.MapPatch("/staff/{userId:guid}", async (Guid userId, UpdateStaffProfileRequest body, ICommandHandler<UpdateStaffProfile, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new UpdateStaffProfile(userId, body.DepartmentId, body.JobTitle), ct)).ToNoContent())
            .WithName("UpdateStaffProfile")
            .WithSummary("Change a staff member's department or job title (audited)")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapGet("/staff/invitations", async (IQueryHandler<ListInvitations, IReadOnlyList<InvitationItem>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListInvitations(), ct)).ToOk())
            .WithName("ListInvitations")
            .WithSummary("Invitations not yet accepted: open, expired or withdrawn")
            .Produces<IReadOnlyList<InvitationItem>>();

        admin.MapPost("/staff/invitations", async (InviteStaff body, ICommandHandler<InviteStaff, InvitationCreated> handler, CancellationToken ct) =>
                (await handler.Handle(body, ct)).ToCreated(i => $"/api/v1/admin/staff/invitations/{i.Id}"))
            .WithName("InviteStaff")
            .WithSummary("Email a seven-day invitation; the person sets their own password (audited)")
            .Produces<InvitationCreated>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/staff/invitations/{id:guid}/resend", async (Guid id, ICommandHandler<ResendInvitation, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new ResendInvitation(id), ct)).ToNoContent())
            .WithName("ResendInvitation")
            .WithSummary("Send a fresh link with a new seven days; the old link stops working (audited)")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/staff/invitations/{id:guid}/revoke", async (Guid id, ICommandHandler<RevokeInvitation, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new RevokeInvitation(id), ct)).ToNoContent())
            .WithName("RevokeInvitation")
            .WithSummary("Withdraw an invitation so its link stops working (audited)")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
