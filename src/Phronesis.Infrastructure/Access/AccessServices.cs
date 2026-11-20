using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Access;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Access;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Configurations.Access;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Infrastructure.Access;

internal sealed class EfRoleReadRepository(PhronesisDbContext db) : IRoleReadRepository
{
    public async Task<IReadOnlyList<RoleSummary>> ListWithHoldersAsync(CancellationToken cancellationToken)
    {
        var roles = await db.Set<Role>().AsNoTracking().ToListAsync(cancellationToken);
        var holders = await db.Set<RoleAssignment>().AsNoTracking()
            .GroupBy(a => a.RoleId)
            .Select(g => new { RoleId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.RoleId, x => x.Count, cancellationToken);
        return roles.Select(r => new RoleSummary(r, holders.GetValueOrDefault(r.Id))).ToList();
    }
}

/// <summary>
/// Makes the database match the permission and role catalogues in code: adds new permissions and roles,
/// corrects drift in system roles, and removes permissions that no longer exist. Every change to a role
/// is audited. Idempotent: a second run changes nothing and records nothing.
/// </summary>
internal sealed partial class AccessCatalogueSeeder(PhronesisDbContext db, IAuditTrail audit, ILogger<AccessCatalogueSeeder> logger) : ReferenceDataSeeder
{
    public override int Order => 10;

    public override async Task SeedAsync(CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var stalePermissions = await SyncPermissionsAsync(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        await SyncRolesAsync(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        // Only after no role grants them any more.
        db.Set<PermissionRecord>().RemoveRange(stalePermissions);
        await db.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<List<PermissionRecord>> SyncPermissionsAsync(CancellationToken cancellationToken)
    {
        var stored = await db.Set<PermissionRecord>().ToDictionaryAsync(p => p.Code, StringComparer.Ordinal, cancellationToken);
        foreach (var definition in Permissions.Catalogue)
        {
            if (stored.Remove(definition.Code, out var record))
            {
                record.Module = definition.Module;
                record.Description = definition.Description;
            }
            else
            {
                db.Add(new PermissionRecord { Code = definition.Code, Module = definition.Module, Description = definition.Description });
            }
        }

        foreach (var code in stored.Keys)
        {
            LogPermissionRetired(logger, code);
        }

        return [.. stored.Values];
    }

    private async Task SyncRolesAsync(CancellationToken cancellationToken)
    {
        var stored = await db.Set<Role>().ToDictionaryAsync(r => r.Key, StringComparer.Ordinal, cancellationToken);
        foreach (var definition in Roles.All)
        {
            if (!stored.TryGetValue(definition.Key, out var role))
            {
                role = Role.Create(definition.Key, definition.Name, definition.Description, definition.Kind, definition.MaxHolders);
                role.GrantExactly(definition.Permissions);
                db.Add(role);
                audit.Record("access.role_created", nameof(Role), role.Key, after: Snapshot(role));
                continue;
            }

            var before = Snapshot(role);
            var described = role.Describe(definition.Name, definition.Description, definition.Kind, definition.MaxHolders);
            var changes = role.GrantExactly(definition.Permissions);
            if (described || changes.Any)
            {
                audit.Record("access.role_synchronised", nameof(Role), role.Key, before, Snapshot(role));
            }
        }

        foreach (var key in stored.Keys.Where(k => Roles.Find(k) is null))
        {
            // Never deleted automatically: people may hold it. A migration decides what happens to them.
            LogUnknownRole(logger, key);
        }
    }

    private static object Snapshot(Role role) => new
    {
        role.Name,
        role.Kind,
        role.MaxHolders,
        Permissions = role.Permissions.Select(p => p.PermissionCode).Order(StringComparer.Ordinal).ToArray(),
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Permission {Code} is no longer in the catalogue and is being removed")]
    private static partial void LogPermissionRetired(ILogger logger, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Role {Key} is in the database but not in the role catalogue; left unchanged")]
    private static partial void LogUnknownRole(ILogger logger, string key);
}
