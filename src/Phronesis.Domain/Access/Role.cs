using Phronesis.Domain.Common;

namespace Phronesis.Domain.Access;

/// <summary>Staff roles open the Staff Console and always require MFA; member roles are the public surfaces.</summary>
public enum RoleKind
{
    Staff,
    Member,
}

/// <summary>
/// A named bundle of permission codes. System roles are defined in code (the role catalogue) and
/// reconciled into the database by the seeder, so every change to what a role may do goes through code
/// review and the generated permission matrix.
/// </summary>
public sealed class Role : AggregateRoot
{
    public const int MaxKeyLength = 50;

    private readonly List<RoleGrant> _permissions = [];

    private Role()
    {
    }

    private Role(string key)
    {
        Key = key;
    }

    /// <summary>Stable code used in tokens and code, e.g. <c>super_admin</c>.</summary>
    public string Key { get; private set; } = string.Empty;

    public string Name { get; private set; } = string.Empty;

    public string Description { get; private set; } = string.Empty;

    public RoleKind Kind { get; private set; }

    /// <summary>Upper limit on people holding the role (Super Admin: 2); null for no limit.</summary>
    public int? MaxHolders { get; private set; }

    public bool RequiresMfa => Kind == RoleKind.Staff;

    public IReadOnlyCollection<RoleGrant> Permissions => _permissions.AsReadOnly();

    public static Role Create(string key, string name, string description, RoleKind kind, int? maxHolders)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key.Length > MaxKeyLength)
        {
            throw new ArgumentException($"Role key exceeds {MaxKeyLength} characters.", nameof(key));
        }

        var role = new Role(key);
        role.Describe(name, description, kind, maxHolders);
        return role;
    }

    /// <summary>Returns true when anything changed.</summary>
    public bool Describe(string name, string description, RoleKind kind, int? maxHolders)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(description);
        if (maxHolders is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHolders), "A holder limit must be at least 1.");
        }

        if (Name == name && Description == description && Kind == kind && MaxHolders == maxHolders)
        {
            return false;
        }

        Name = name;
        Description = description;
        Kind = kind;
        MaxHolders = maxHolders;
        return true;
    }

    /// <summary>Makes the role grant exactly <paramref name="codes"/>; reports what was added and removed.</summary>
    public PermissionChanges GrantExactly(IEnumerable<string> codes)
    {
        ArgumentNullException.ThrowIfNull(codes);
        var wanted = codes.ToHashSet(StringComparer.Ordinal);
        var current = _permissions.Select(p => p.PermissionCode).ToHashSet(StringComparer.Ordinal);

        var added = wanted.Except(current).Order(StringComparer.Ordinal).ToList();
        var removed = current.Except(wanted).Order(StringComparer.Ordinal).ToList();

        _permissions.RemoveAll(p => removed.Contains(p.PermissionCode));
        _permissions.AddRange(added.Select(code => new RoleGrant(code)));
        return new PermissionChanges(added, removed);
    }

    public bool Grants(string permissionCode) => _permissions.Exists(p => p.PermissionCode == permissionCode);
}

/// <summary>One permission held by a role (owned by <see cref="Role"/>).</summary>
public sealed record RoleGrant(string PermissionCode);

public sealed record PermissionChanges(IReadOnlyList<string> Added, IReadOnlyList<string> Removed)
{
    public bool Any => Added.Count > 0 || Removed.Count > 0;
}
