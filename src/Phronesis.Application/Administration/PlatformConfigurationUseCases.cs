using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Admin;
using Phronesis.Domain.Common;
using EmailAddress = Phronesis.Domain.Identity.EmailAddress;

namespace Phronesis.Application.Administration;

// ---------------------------------------------------------------- settings

/// <param name="Value">The value in force.</param>
/// <param name="IsDefault">Whether the built-in default applies.</param>
/// <param name="ChangedAt">When staff last changed it or put it back; null if never.</param>
public sealed record SettingView(
    string Key, string Group, string Name, string Description, string Unit, int Value, int Default, int Min, int Max, bool IsDefault,
    Guid? ChangedBy, DateTimeOffset? ChangedAt)
{
    public static SettingView Of(SettingDefinition d, SystemSetting? stored)
    {
        var own = stored?.Value is { } v && d.Allows(v) ? v : (int?)null;
        return new(d.Key, d.Group, d.Name, d.Description, d.Unit, own ?? d.Default, d.Default, d.Min, d.Max, own is null, stored?.ChangedBy, stored?.ChangedAt);
    }
}

/// <summary>Every setting with its value, limits and default.</summary>
public sealed record ListSettings : IQuery<IReadOnlyList<SettingView>>;

internal sealed class ListSettingsHandler(IPlatformConfigurationRepository repository) : IQueryHandler<ListSettings, IReadOnlyList<SettingView>>
{
    public async Task<Result<IReadOnlyList<SettingView>>> Handle(ListSettings query, CancellationToken cancellationToken)
    {
        var stored = (await repository.SettingsAsync(cancellationToken)).ToDictionary(s => s.Key, StringComparer.Ordinal);
        return SystemSettings.All.Select(d => SettingView.Of(d, stored.GetValueOrDefault(d.Key))).ToList();
    }
}

/// <param name="Value">Null puts the setting back to its default.</param>
[Audited("admin.settings.set")]
public sealed record SetSetting(string Key, int? Value) : ICommand<SettingView>;

internal sealed class SetSettingHandler(
    IPlatformConfigurationRepository repository, IPlatformConfiguration platform, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<SetSetting, SettingView>
{
    public async Task<Result<SettingView>> Handle(SetSetting command, CancellationToken cancellationToken)
    {
        if (SystemSettings.Find(command.Key) is not { } definition)
        {
            return Error.NotFound("admin.setting_not_found", "There is no such setting.");
        }

        if (command.Value is { } value && !definition.Allows(value))
        {
            return new ValidationError(new Dictionary<string, string[]>
            {
                ["value"] = [$"Enter a whole number from {definition.Min} to {definition.Max}."],
            });
        }

        var setting = await repository.SettingAsync(definition.Key, cancellationToken);
        var before = new { setting.Value };
        if (setting.Set(command.Value, user.RequiredUserId, clock.UtcNow))
        {
            audit.Record("admin.settings.set", nameof(SystemSetting), setting.Key, before, new { setting.Value });
            platform.Invalidate();
        }

        return SettingView.Of(definition, setting);
    }
}

// ---------------------------------------------------------------- organisation profile

/// <summary>What anyone may see: how to reach the organisation. Tax and registration details are only on invoices.</summary>
public sealed record OrganisationContact(string Name, string? Email, string? Phone, string? Address);

public sealed record GetOrganisationContact : IQuery<OrganisationContact>;

internal sealed class GetOrganisationContactHandler(IPlatformConfiguration platform) : IQueryHandler<GetOrganisationContact, OrganisationContact>
{
    public async Task<Result<OrganisationContact>> Handle(GetOrganisationContact query, CancellationToken cancellationToken)
    {
        var o = (await platform.CurrentAsync(cancellationToken)).Organisation;
        return new OrganisationContact(o.Name, o.Email, o.Phone, o.Address);
    }
}

public sealed record OrganisationView(
    string Name, string? LegalName, string? KraPin, string? Email, string? Phone, string? Address, Guid? ChangedBy, DateTimeOffset? ChangedAt)
{
    public static OrganisationView Of(OrganisationProfile p) => new(p.Name, p.LegalName, p.KraPin, p.Email, p.Phone, p.Address, p.ChangedBy, p.ChangedAt);
}

public sealed record GetOrganisation : IQuery<OrganisationView>;

internal sealed class GetOrganisationHandler(IPlatformConfigurationRepository repository) : IQueryHandler<GetOrganisation, OrganisationView>
{
    public async Task<Result<OrganisationView>> Handle(GetOrganisation query, CancellationToken cancellationToken) =>
        OrganisationView.Of(await repository.OrganisationAsync(cancellationToken));
}

/// <summary>Replaces the profile. It is printed on emails, invoices and receipts made from now on.</summary>
[Audited("admin.organisation.set")]
public sealed record SetOrganisation(string Name, string? LegalName, string? KraPin, string? Email, string? Phone, string? Address) : ICommand<OrganisationView>;

internal sealed class SetOrganisationValidator : AbstractValidator<SetOrganisation>
{
    public SetOrganisationValidator()
    {
        RuleFor(c => c.Name).NotEmpty().WithMessage("Enter the name people know the organisation by.")
            .MaximumLength(OrganisationDetails.MaxNameLength).WithMessage($"Use at most {OrganisationDetails.MaxNameLength} characters.");
        RuleFor(c => c.LegalName).MaximumLength(OrganisationDetails.MaxLegalNameLength)
            .WithMessage($"Use at most {OrganisationDetails.MaxLegalNameLength} characters.");
        RuleFor(c => c.KraPin).Matches(@"^\s*[A-Za-z]\d{9}[A-Za-z]\s*$").When(c => !string.IsNullOrWhiteSpace(c.KraPin))
            .WithMessage("A KRA PIN is a letter, 9 digits and a letter, e.g. P051234567X.");
        RuleFor(c => c.Email).Must(e => EmailAddress.Create(e!).IsSuccess).When(c => !string.IsNullOrWhiteSpace(c.Email))
            .WithMessage("Enter a valid email address.");
        RuleFor(c => c.Phone).Must(p => KenyanPhoneNumber.Normalize(p) is not null).When(c => !string.IsNullOrWhiteSpace(c.Phone))
            .WithMessage("Enter a Kenyan mobile number, e.g. 0712 345 678.");
        RuleFor(c => c.Address).MaximumLength(OrganisationDetails.MaxAddressLength)
            .WithMessage($"Use at most {OrganisationDetails.MaxAddressLength} characters.");
    }
}

internal sealed class SetOrganisationHandler(
    IPlatformConfigurationRepository repository, IPlatformConfiguration platform, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<SetOrganisation, OrganisationView>
{
    public async Task<Result<OrganisationView>> Handle(SetOrganisation command, CancellationToken cancellationToken)
    {
        var profile = await repository.OrganisationAsync(cancellationToken);
        var before = profile.Details;
        var details = new OrganisationDetails(
            OneLine(command.Name)!, OneLine(command.LegalName), OneLine(command.KraPin)?.ToUpperInvariant(), OneLine(command.Email),
            KenyanPhoneNumber.Normalize(command.Phone), OneLine(command.Address));
        if (profile.Set(details, user.RequiredUserId, clock.UtcNow))
        {
            audit.Record("admin.organisation.set", nameof(OrganisationProfile), profile.Id.ToString(), Audited(before), Audited(profile.Details));
            platform.Invalidate();
        }

        return OrganisationView.Of(profile);
    }

    /// <summary>
    /// People's KRA PINs are hidden in the audit trail. The organisation's own is printed on every invoice, and a change to
    /// it must be readable, so it is recorded as its tax number.
    /// </summary>
    private static object Audited(OrganisationDetails d) => new { d.Name, d.LegalName, TaxNumber = d.KraPin, d.Email, d.Phone, d.Address };

    private static string? OneLine(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

// ---------------------------------------------------------------- maintenance mode

/// <summary>Public: whether the platform is closed for maintenance, and what to tell people.</summary>
public sealed record GetMaintenanceState : IQuery<MaintenanceState>;

internal sealed class GetMaintenanceStateHandler(IPlatformConfiguration platform) : IQueryHandler<GetMaintenanceState, MaintenanceState>
{
    public async Task<Result<MaintenanceState>> Handle(GetMaintenanceState query, CancellationToken cancellationToken) =>
        (await platform.CurrentAsync(cancellationToken)).Maintenance;
}

public sealed record MaintenanceView(bool Active, string? Message, DateTimeOffset? ExpectedEnd, Guid? ChangedBy, DateTimeOffset? ChangedAt)
{
    public static MaintenanceView Of(MaintenanceMode m) => new(m.Active, m.Message, m.ExpectedEnd, m.ChangedBy, m.ChangedAt);
}

public sealed record GetMaintenance : IQuery<MaintenanceView>;

internal sealed class GetMaintenanceHandler(IPlatformConfigurationRepository repository) : IQueryHandler<GetMaintenance, MaintenanceView>
{
    public async Task<Result<MaintenanceView>> Handle(GetMaintenance query, CancellationToken cancellationToken) =>
        MaintenanceView.Of(await repository.MaintenanceAsync(cancellationToken));
}

/// <summary>Closes the platform for maintenance, changes what people are told while it is closed, or opens it again.</summary>
/// <param name="ExpectedEnd">Only what people are told: the platform stays closed until someone opens it.</param>
[Audited("admin.maintenance.set")]
public sealed record SetMaintenance(bool Active, string? Message, DateTimeOffset? ExpectedEnd) : ICommand<MaintenanceView>;

internal sealed class SetMaintenanceValidator : AbstractValidator<SetMaintenance>
{
    public SetMaintenanceValidator(IClock clock) =>
        When(c => c.Active, () =>
        {
            RuleFor(c => c.Message).NotEmpty().WithMessage("Say what people should be told, e.g. what is happening and when to come back.")
                .MaximumLength(MaintenanceMode.MaxMessageLength).WithMessage($"Use at most {MaintenanceMode.MaxMessageLength} characters.");
            RuleFor(c => c.ExpectedEnd).Must(e => e is null || (e > clock.UtcNow && e <= clock.UtcNow.AddDays(7)))
                .WithMessage("Choose a time in the next 7 days, or leave it out.");
        });
}

internal sealed class SetMaintenanceHandler(
    IPlatformConfigurationRepository repository, IPlatformConfiguration platform, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<SetMaintenance, MaintenanceView>
{
    public async Task<Result<MaintenanceView>> Handle(SetMaintenance command, CancellationToken cancellationToken)
    {
        var mode = await repository.MaintenanceAsync(cancellationToken);
        var before = new { mode.Active, mode.Message, mode.ExpectedEnd };
        var changed = command.Active
            ? mode.Start(command.Message!, command.ExpectedEnd?.ToUniversalTime(), user.RequiredUserId, clock.UtcNow)
            : mode.End(user.RequiredUserId, clock.UtcNow);
        if (changed)
        {
            audit.Record("admin.maintenance.set", nameof(MaintenanceMode), mode.Id.ToString(), before, new { mode.Active, mode.Message, mode.ExpectedEnd });
            platform.Invalidate();
        }

        return MaintenanceView.Of(mode);
    }
}
