using System.Collections.Frozen;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Admin;
using Phronesis.Domain.Notifications;

namespace Phronesis.Application.Administration;

/// <summary>A whole number staff may change within limits.</summary>
/// <param name="Unit">What the number counts, e.g. "days".</param>
public sealed record SettingDefinition(string Key, string Group, string Name, string Description, string Unit, int Default, int Min, int Max)
{
    public bool Allows(int value) => value >= Min && value <= Max;
}

/// <summary>
/// The settings staff can change (P10.1). Only values something reads are listed, and each takes effect at once.
/// Left in server configuration on purpose: secrets, and the Paybill number, because whoever could change it here could
/// send the platform's income elsewhere. The class rules people agree to (free cancellation, moves, reporting a missed
/// class) are fixed in code, since changing them means changing the published terms.
/// </summary>
public static class SystemSettings
{
    public static readonly SettingDefinition InvoiceDays = new(
        "payments.invoice_days", "Payments", "Time to pay an invoice",
        "How long an invoice stays open before it expires unpaid. Applies to invoices issued from now on.", "days", 3, 1, 30);

    public static readonly SettingDefinition PopularDays = new(
        "store.popular_days", "Exam papers store", "Period for “most popular”",
        "How many recent days of previews the store counts when sorting papers by popularity.", "days", 30, 7, 90);

    public static readonly SettingDefinition OpenClassQuestions = new(
        "classes.open_questions", "Live classes", "Unanswered questions per person",
        "How many questions one learner or guardian can have waiting for an answer in one class.", "questions", 5, 1, 20);

    public static readonly SettingDefinition OpenInvitations = new(
        "family.open_invitations", "Families", "Open invitations per person",
        "How many guardian or learner invitations one person can have waiting to be accepted.", "invitations", 10, 1, 30);

    public static readonly SettingDefinition OpenSupportRequests = new(
        "support.open_requests", "Help desk", "Open requests per person",
        "How many support requests one person can have open at a time.", "requests", 10, 1, 50);

    public static readonly SettingDefinition DigestHour = new(
        "notifications.digest_hour", "Notifications", "Daily digest time",
        "The hour, in Nairobi time on a 24-hour clock, from which daily notification digests are emailed.", "o'clock", 7, 5, 21);

    // How long working records are kept (P10.3). The lower limits leave time to look into something that went wrong.
    public static readonly SettingDefinition KeepSecurityEvents = new(
        "retention.security_events_days", "Keeping records", "Sign-in and security activity",
        "How long sign-in and security activity is kept, once the nightly clean-up is on.", "days", 730, 365, 3650);

    public static readonly SettingDefinition KeepNotices = new(
        "retention.notices_days", "Keeping records", "Inbox notices",
        "How long notices stay in people's inboxes, once the nightly clean-up is on.", "days", 365, 90, 1825);

    public static readonly SettingDefinition KeepSignIns = new(
        "retention.sign_ins_days", "Keeping records", "Ended sign-ins and used links",
        "How long ended sign-ins and used or expired links and codes are kept, once the nightly clean-up is on.", "days", 90, 30, 730);

    public static readonly SettingDefinition KeepMessages = new(
        "retention.messages_days", "Keeping records", "Delivered background messages",
        "How long internal messages are kept after delivery, once the nightly clean-up is on.", "days", 30, 7, 365);

    public static readonly IReadOnlyList<SettingDefinition> All =
        [InvoiceDays, PopularDays, OpenClassQuestions, OpenInvitations, OpenSupportRequests, DigestHour, KeepSecurityEvents, KeepNotices, KeepSignIns, KeepMessages];

    private static readonly FrozenDictionary<string, SettingDefinition> ByKey = All.ToFrozenDictionary(s => s.Key, StringComparer.Ordinal);

    public static SettingDefinition? Find(string key) => ByKey.GetValueOrDefault(key);
}

/// <summary>Whether the platform is closed for maintenance, and what people are told.</summary>
public sealed record MaintenanceState(bool Active, string? Message, DateTimeOffset? ExpectedEnd)
{
    public static readonly MaintenanceState Off = new(false, null, null);
}

/// <summary>Everything staff configure, read together.</summary>
/// <param name="ChangedSettings">Settings with a value of their own, by key.</param>
public sealed record PlatformSnapshot(
    IReadOnlyDictionary<string, int> ChangedSettings, OrganisationDetails Organisation, MaintenanceState Maintenance, NoticeWordings Wordings)
{
    /// <summary>Nothing configured yet.</summary>
    public static readonly PlatformSnapshot Default =
        new(new Dictionary<string, int>(), OrganisationDetails.Default, MaintenanceState.Off, NoticeWordings.BuiltIn);

    /// <summary>The value in force. One stored before its limits were tightened is ignored.</summary>
    public int this[SettingDefinition setting]
    {
        get
        {
            ArgumentNullException.ThrowIfNull(setting);
            return ChangedSettings.TryGetValue(setting.Key, out var value) && setting.Allows(value) ? value : setting.Default;
        }
    }
}

/// <summary>Fast, cached reads of what staff configure. Used on every request (maintenance mode) and by senders.</summary>
public interface IPlatformConfiguration
{
    Task<PlatformSnapshot> CurrentAsync(CancellationToken cancellationToken);

    /// <summary>Drops cached state after a change so it applies immediately on this instance.</summary>
    void Invalidate();
}

public static class PlatformConfigurationReads
{
    public static async Task<int> SettingAsync(this IPlatformConfiguration platform, SettingDefinition setting, CancellationToken cancellationToken) =>
        (await platform.CurrentAsync(cancellationToken))[setting];

    public static async Task<NoticeWordings> WordingsAsync(this IPlatformConfiguration platform, CancellationToken cancellationToken) =>
        (await platform.CurrentAsync(cancellationToken)).Wordings;

    /// <summary>How long an invoice issued now stays open.</summary>
    public static async Task<TimeSpan> InvoiceValidityAsync(this IPlatformConfiguration platform, CancellationToken cancellationToken) =>
        TimeSpan.FromDays(await platform.SettingAsync(SystemSettings.InvoiceDays, cancellationToken));
}

public interface IPlatformConfigurationRepository
{
    Task<IReadOnlyList<SystemSetting>> SettingsAsync(CancellationToken cancellationToken);

    /// <summary>The stored row, or a new one that will be saved.</summary>
    Task<SystemSetting> SettingAsync(string key, CancellationToken cancellationToken);

    Task<OrganisationProfile> OrganisationAsync(CancellationToken cancellationToken);

    Task<MaintenanceMode> MaintenanceAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<NoticeWording>> WordingsAsync(CancellationToken cancellationToken);

    Task<NoticeWording> WordingAsync(string code, CancellationToken cancellationToken);
}

/// <summary>Invalidates again after commit, so a reload racing the transaction cannot keep a stale value.</summary>
internal sealed class InvalidatePlatformConfigurationOnChange(IPlatformConfiguration platform)
    : IDomainEventHandler<PlatformConfigurationChanged>, IDomainEventHandler<NoticeWordingChanged>
{
    public Task Handle(PlatformConfigurationChanged domainEvent, CancellationToken cancellationToken)
    {
        platform.Invalidate();
        return Task.CompletedTask;
    }

    public Task Handle(NoticeWordingChanged domainEvent, CancellationToken cancellationToken)
    {
        platform.Invalidate();
        return Task.CompletedTask;
    }
}
