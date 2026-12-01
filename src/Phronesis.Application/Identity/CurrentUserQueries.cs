using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Compliance;
using Phronesis.Domain.Access;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Identity;

/// <summary>Web surfaces (target architecture §1.2). The web app shows only those listed for the person.</summary>
public static class Surfaces
{
    public const string Learn = "learn";
    public const string Family = "family";
    public const string Teach = "teach";
    public const string Staff = "staff";

    /// <summary>Every signed-in person has an account area.</summary>
    public const string Account = "account";

    public static IReadOnlyList<string> For(IEnumerable<string> roleKeys)
    {
        var roles = roleKeys.Select(Roles.Find).OfType<RoleDefinition>().ToList();
        var surfaces = new List<string>();
        if (roles.Exists(r => r.Kind == RoleKind.Staff))
        {
            surfaces.Add(Staff);
        }

        if (roles.Contains(Roles.Teacher))
        {
            surfaces.Add(Teach);
        }

        if (roles.Contains(Roles.Learner))
        {
            surfaces.Add(Learn);
        }

        if (roles.Contains(Roles.Guardian))
        {
            surfaces.Add(Family);
        }

        surfaces.Add(Account);
        return surfaces;
    }
}

public sealed record CurrentUserResponse(Guid Id, string DisplayName, string Email);

/// <param name="Enabled">Two-step verification is on for this account.</param>
/// <param name="StaffAccessNeedsSetUp">
/// The person holds a staff role but this session did not pass two-step verification, so staff access is
/// withheld until they set it up (or sign in again with it).
/// </param>
public sealed record MfaSummary(bool Enabled, bool StaffAccessNeedsSetUp);

/// <param name="PendingAgreements">Current terms or privacy versions not yet accepted; the web app asks before anything else.</param>
/// <param name="ProfilesToComplete">Onboarding details still missing (<c>learner</c>, <c>guardian</c>); asked for after the agreements.</param>
public sealed record MeResponse(
    CurrentUserResponse User,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string> Surfaces,
    IReadOnlyList<PendingAgreement> PendingAgreements,
    MfaSummary Mfa,
    IReadOnlyList<string> ProfilesToComplete);

/// <summary>Who is signed in, with roles and permissions read fresh from the database (not from the token).</summary>
public sealed record GetMe : IQuery<MeResponse>;

internal sealed class GetMeHandler(
    ICurrentUser current,
    IIdentityRepository identity,
    IAccessGrantsReader grants,
    IMfaRepository mfa,
    People.IPeopleRepository people,
    AgreementStatus agreements)
    : IQueryHandler<GetMe, MeResponse>
{
    public async Task<Result<MeResponse>> Handle(GetMe query, CancellationToken cancellationToken)
    {
        var user = await identity.FindUserAsync(current.RequiredUserId, cancellationToken);
        if (user is not { CanSignIn: true })
        {
            return AuthErrors.SessionEnded;
        }

        var session = current.SessionId is { } sid ? await identity.FindSessionAsync(sid, cancellationToken) : null;
        var verified = session?.MfaVerified ?? false;
        var access = await grants.ForUserAsync(user.Id, includeStaffRoles: verified, cancellationToken);
        var all = verified ? access : await grants.ForUserAsync(user.Id, includeStaffRoles: true, cancellationToken);
        var holdsStaffRole = all.Roles.Any(r => Roles.Find(r)?.Kind == RoleKind.Staff);
        var authenticator = await mfa.FindAuthenticatorAsync(user.Id, cancellationToken);

        return new MeResponse(
            new CurrentUserResponse(user.Id, user.DisplayName, user.Email),
            access.Roles,
            access.Permissions,
            Surfaces.For(access.Roles),
            await agreements.PendingForAsync(user.Id, cancellationToken),
            new MfaSummary(authenticator is { IsConfirmed: true }, holdsStaffRole && !verified),
            await People.ProfilesToComplete.ForAsync(user.Id, access.Roles, people, cancellationToken));
    }
}
