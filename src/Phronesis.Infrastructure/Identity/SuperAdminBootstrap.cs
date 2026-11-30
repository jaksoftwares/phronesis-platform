using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Access;
using Phronesis.Domain.Common;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Persistence;
using IPasswordHasher = Phronesis.Application.Identity.IPasswordHasher;

namespace Phronesis.Infrastructure.Identity;

/// <summary>
/// Creates the first Super Admin on a new installation (<c>create-super-admin &lt;email&gt; &lt;name&gt;</c>,
/// password on standard input so it never appears in shell history or the process list). Refuses once any
/// Super Admin exists: from then on staff are invited from the Staff Console.
/// </summary>
internal sealed partial class SuperAdminBootstrap(
    PhronesisDbContext db,
    IPasswordHasher hasher,
    Application.Identity.PasswordPolicy policy,
    IAuditTrail audit,
    IClock clock,
    ILogger<SuperAdminBootstrap> logger)
{
    public async Task<int> RunAsync(string email, string displayName, string? password, CancellationToken cancellationToken)
    {
        var role = await db.Set<Role>().SingleOrDefaultAsync(r => r.Key == Roles.SuperAdmin.Key, cancellationToken);
        if (role is null)
        {
            LogNotSeeded(logger);
            return 3;
        }

        if (await db.Set<RoleAssignment>().AnyAsync(a => a.RoleId == role.Id, cancellationToken))
        {
            LogAlreadyExists(logger);
            return 4;
        }

        if (await policy.CheckAsync(password, "password", email, displayName, cancellationToken) is { } weak)
        {
            LogWeakPassword(logger, weak.Errors["password"][0]);
            return 5;
        }

        var now = clock.UtcNow;
        var created = User.Create(email, displayName, now);
        if (created.IsFailure)
        {
            LogInvalidDetails(logger, created.Error is ValidationError v ? string.Join(", ", v.Errors.Keys) : created.Error.Code);
            return 6;
        }

        var user = created.Value;
        if (await db.Set<User>().AnyAsync(u => u.NormalizedEmail == user.NormalizedEmail, cancellationToken))
        {
            LogEmailTaken(logger);
            return 7;
        }

        // The operator running this on the server vouches for the address.
        user.VerifyEmail(now);
        db.Add(user);
        db.Add(PasswordCredential.Create(user.Id, hasher.Hash(password!), now));
        db.Add(RoleAssignment.Create(user.Id, role, assignedBy: null, now));
        db.Add(Domain.Staff.StaffProfile.Create(user.Id, departmentId: null, jobTitle: null, invitedBy: null, now).Value);
        audit.Record("access.super_admin_bootstrapped", nameof(User), user.Id.ToString(), after: new { user.DisplayName, Role = role.Key });
        await db.SaveChangesAsync(cancellationToken);

        LogCreated(logger, user.Id);
        return 0;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Roles are not seeded yet. Run the seed command first")]
    private static partial void LogNotSeeded(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "A Super Admin already exists. Invite further staff from the Staff Console")]
    private static partial void LogAlreadyExists(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "The password on standard input was refused: {Reason}")]
    private static partial void LogWeakPassword(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Invalid {Fields}")]
    private static partial void LogInvalidDetails(ILogger logger, string fields);

    [LoggerMessage(Level = LogLevel.Error, Message = "An account with that email address already exists")]
    private static partial void LogEmailTaken(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Super Admin {UserId} created and can now sign in")]
    private static partial void LogCreated(ILogger logger, Guid userId);
}
