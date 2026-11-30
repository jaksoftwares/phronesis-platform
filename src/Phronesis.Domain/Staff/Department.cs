using Phronesis.Domain.Common;

namespace Phronesis.Domain.Staff;

/// <summary>A team staff belong to (e.g. "Finance", "Academic"). Managed in the Staff Console.</summary>
public sealed class Department : AggregateRoot
{
    public const int MaxNameLength = 80;

    private Department()
    {
    }

    private Department(string name)
    {
        Name = name;
    }

    public string Name { get; private set; } = string.Empty;

    /// <summary>Lower-cased name; unique, so two departments can't differ only by letter case.</summary>
    public string NormalizedName { get; private set; } = string.Empty;

    public static Result<Department> Create(string name)
    {
        var department = new Department(string.Empty);
        var named = department.Rename(name);
        return named.IsFailure ? named.Error : department;
    }

    public Result Rename(string name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > MaxNameLength)
        {
            return Result.Failure(StaffErrors.InvalidDepartmentName);
        }

        Name = trimmed;
        NormalizedName = Normalize(trimmed);
        return Result.Success();
    }

    public static string Normalize(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.Trim().ToLowerInvariant();
    }
}
