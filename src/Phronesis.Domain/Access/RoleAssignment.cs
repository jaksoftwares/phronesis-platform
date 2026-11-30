using Phronesis.Domain.Common;

namespace Phronesis.Domain.Access;

/// <summary>
/// A person holds a role. Refers to the user by ID only (modules never share entity types).
/// Who may assign or remove which role (separation of duties) is decided by the Staff Console's use cases.
/// </summary>
public sealed class RoleAssignment : AggregateRoot
{
    private RoleAssignment()
    {
    }

    private RoleAssignment(Guid userId, Guid roleId, Guid? assignedBy, DateTimeOffset assignedAt)
    {
        UserId = userId;
        RoleId = roleId;
        AssignedBy = assignedBy;
        AssignedAt = assignedAt;
    }

    public Guid UserId { get; private set; }

    public Guid RoleId { get; private set; }

    /// <summary>Null only for system actions (e.g. the learner role granted at sign-up, or the bootstrap Super Admin).</summary>
    public Guid? AssignedBy { get; private set; }

    public DateTimeOffset AssignedAt { get; private set; }

    public static RoleAssignment Create(Guid userId, Role role, Guid? assignedBy, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(role);
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("A role must be assigned to a user.", nameof(userId));
        }

        var assignment = new RoleAssignment(userId, role.Id, assignedBy, at);
        assignment.Raise(new RoleAssigned(userId, role.Key, assignedBy, at));
        return assignment;
    }

    /// <summary>Records who took the role away; the caller then deletes the assignment.</summary>
    public void Remove(string roleKey, Guid removedBy, DateTimeOffset at) =>
        Raise(new RoleRemoved(UserId, roleKey, removedBy, at));
}

public sealed record RoleAssigned(Guid UserId, string RoleKey, Guid? AssignedBy, DateTimeOffset At) : DomainEvent(At);

public sealed record RoleRemoved(Guid UserId, string RoleKey, Guid RemovedBy, DateTimeOffset At) : DomainEvent(At);
