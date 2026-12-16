using Phronesis.Domain.Common;

namespace Phronesis.Domain.Admin;

/// <summary>Staff changed a setting, the organisation profile or maintenance mode: cached configuration is out of date.</summary>
public sealed record PlatformConfigurationChanged(string What, Guid ChangedBy, DateTimeOffset At) : DomainEvent(At);

/// <summary>
/// A system setting staff have changed from its built-in default. The catalogue of settings, with their types, limits
/// and defaults, is in the application; only changed values are stored. <see cref="Value"/> is null once it is put back
/// to the default, so who did that and when is kept.
/// </summary>
public sealed class SystemSetting : AggregateRoot
{
    public const int MaxKeyLength = 80;

    private SystemSetting()
    {
    }

    public string Key { get; private set; } = string.Empty;

    public int? Value { get; private set; }

    public Guid? ChangedBy { get; private set; }

    public DateTimeOffset? ChangedAt { get; private set; }

    public static SystemSetting Create(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return new SystemSetting { Key = key };
    }

    /// <summary>Returns false when nothing changes (no event, no audit noise).</summary>
    public bool Set(int? value, Guid by, DateTimeOffset at)
    {
        if (Value == value)
        {
            return false;
        }

        (Value, ChangedBy, ChangedAt) = (value, by, at);
        Raise(new PlatformConfigurationChanged("setting:" + Key, by, at));
        return true;
    }
}

/// <summary>Who runs the platform, as shown on emails, invoices and receipts. Blank details are null.</summary>
/// <param name="Name">The name people know it by.</param>
/// <param name="LegalName">The registered business name, printed on invoices when it differs.</param>
/// <param name="KraPin">Printed on invoices and receipts.</param>
/// <param name="Phone">In E.164 form, e.g. +254712345678.</param>
public sealed record OrganisationDetails(
    string Name, string? LegalName = null, string? KraPin = null, string? Email = null, string? Phone = null, string? Address = null)
{
    public const int MaxNameLength = 40;
    public const int MaxLegalNameLength = 100;
    public const int MaxEmailLength = 254;
    public const int MaxAddressLength = 160;

    /// <summary>Used until staff fill in the profile.</summary>
    public static readonly OrganisationDetails Default = new("Phronesis Homeschool", Address: "Kenya");
}

/// <summary>The organisation profile: one row.</summary>
public sealed class OrganisationProfile : AggregateRoot
{
    /// <summary>A fixed id, so there can only ever be one.</summary>
    public static readonly Guid TheId = new("0197a000-0000-7000-8000-000000000001");

    private OrganisationProfile()
        : base(TheId)
    {
    }

    public string Name { get; private set; } = OrganisationDetails.Default.Name;

    public string? LegalName { get; private set; } = OrganisationDetails.Default.LegalName;

    public string? KraPin { get; private set; }

    public string? Email { get; private set; }

    public string? Phone { get; private set; }

    public string? Address { get; private set; } = OrganisationDetails.Default.Address;

    public Guid? ChangedBy { get; private set; }

    public DateTimeOffset? ChangedAt { get; private set; }

    public OrganisationDetails Details => new(Name, LegalName, KraPin, Email, Phone, Address);

    public static OrganisationProfile Create() => new();

    public bool Set(OrganisationDetails details, Guid by, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(details);
        ArgumentException.ThrowIfNullOrWhiteSpace(details.Name);
        if (details == Details)
        {
            return false;
        }

        (Name, LegalName, KraPin, Email, Phone, Address) = (details.Name, details.LegalName, details.KraPin, details.Email, details.Phone, details.Address);
        (ChangedBy, ChangedAt) = (by, at);
        Raise(new PlatformConfigurationChanged("organisation", by, at));
        return true;
    }
}

/// <summary>
/// Maintenance mode: one row. While on, everyone but the staff running the maintenance is told the platform is closed
/// for now, with <see cref="Message"/>. It stays on until someone turns it off: <see cref="ExpectedEnd"/> is only what
/// people are told.
/// </summary>
public sealed class MaintenanceMode : AggregateRoot
{
    public const int MaxMessageLength = 300;

    /// <summary>A fixed id, so there can only ever be one.</summary>
    public static readonly Guid TheId = new("0197a000-0000-7000-8000-000000000002");

    private MaintenanceMode()
        : base(TheId)
    {
    }

    public bool Active { get; private set; }

    public string? Message { get; private set; }

    public DateTimeOffset? ExpectedEnd { get; private set; }

    public Guid? ChangedBy { get; private set; }

    public DateTimeOffset? ChangedAt { get; private set; }

    public static MaintenanceMode Create() => new();

    /// <summary>Turns it on, or changes what people are told while it is on.</summary>
    public bool Start(string message, DateTimeOffset? expectedEnd, Guid by, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return Change(true, message.Trim(), expectedEnd, by, at);
    }

    public bool End(Guid by, DateTimeOffset at) => Change(false, null, null, by, at);

    private bool Change(bool active, string? message, DateTimeOffset? expectedEnd, Guid by, DateTimeOffset at)
    {
        if (Active == active && Message == message && ExpectedEnd == expectedEnd)
        {
            return false;
        }

        (Active, Message, ExpectedEnd, ChangedBy, ChangedAt) = (active, message, expectedEnd, by, at);
        Raise(new PlatformConfigurationChanged("maintenance", by, at));
        return true;
    }
}
