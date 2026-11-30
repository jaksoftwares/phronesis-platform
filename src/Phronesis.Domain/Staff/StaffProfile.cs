using Phronesis.Domain.Common;

namespace Phronesis.Domain.Staff;

/// <summary>
/// Marks an account as a member of staff, with their department and job title. Only staff members can
/// hold staff roles. Refers to the account by ID only; whether it may sign in lives on the account.
/// </summary>
public sealed class StaffProfile : AggregateRoot
{
    public const int MaxJobTitleLength = 100;

    private StaffProfile()
    {
    }

    private StaffProfile(Guid userId, Guid? departmentId, string? jobTitle, Guid? invitedBy, DateTimeOffset at)
    {
        UserId = userId;
        DepartmentId = departmentId;
        JobTitle = jobTitle;
        InvitedBy = invitedBy;
        JoinedAt = at;
    }

    public Guid UserId { get; private set; }

    public Guid? DepartmentId { get; private set; }

    public string? JobTitle { get; private set; }

    /// <summary>Who invited them; null for the bootstrap Super Admin.</summary>
    public Guid? InvitedBy { get; private set; }

    public DateTimeOffset JoinedAt { get; private set; }

    public static Result<StaffProfile> Create(Guid userId, Guid? departmentId, string? jobTitle, Guid? invitedBy, DateTimeOffset at)
    {
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("A staff profile belongs to an account.", nameof(userId));
        }

        var profile = new StaffProfile(userId, null, null, invitedBy, at);
        var updated = profile.Update(departmentId, jobTitle);
        return updated.IsFailure ? updated.Error : profile;
    }

    public Result Update(Guid? departmentId, string? jobTitle)
    {
        if (StaffErrors.CheckJobTitle(jobTitle) is { } error)
        {
            return Result.Failure(error);
        }

        DepartmentId = departmentId;
        JobTitle = string.IsNullOrWhiteSpace(jobTitle) ? null : jobTitle.Trim();
        return Result.Success();
    }
}

public static class StaffErrors
{
    public static readonly Error InvalidDepartmentName = new ValidationError(new Dictionary<string, string[]>
    {
        ["name"] = [$"Enter a department name of 1 to {Department.MaxNameLength} characters."],
    });

    public static readonly Error InvalidJobTitle = new ValidationError(new Dictionary<string, string[]>
    {
        ["jobTitle"] = [$"Keep the job title to {StaffProfile.MaxJobTitleLength} characters."],
    });

    internal static Error? CheckJobTitle(string? jobTitle) =>
        jobTitle is not null && jobTitle.Trim().Length > StaffProfile.MaxJobTitleLength ? InvalidJobTitle : null;
}
