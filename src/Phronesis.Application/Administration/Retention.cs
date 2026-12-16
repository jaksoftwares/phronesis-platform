using Phronesis.Application.Abstractions;
using Phronesis.Domain.Admin;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Administration;

/// <summary>Old records the nightly clean-up may remove, and the setting that says how long they are kept.</summary>
public sealed record RetentionRule(string Key, string Name, string Description, SettingDefinition Period);

/// <summary>
/// How long records are kept (P10.3). Only working records are ever removed. The audit trail, payments, people, learning
/// records and content are not here on purpose: nothing removes them. The clean-up is off until a Super Admin turns it on,
/// because what it removes can't be brought back and the periods need legal advice first.
/// </summary>
public static class RetentionRules
{
    /// <summary>Stored with the settings but not listed among them: only a Super Admin may change it.</summary>
    public const string Switch = "retention.enabled";

    public const string RunAction = "retention.run";

    /// <summary>When the clean-up starts, in Nairobi.</summary>
    public static readonly TimeOnly StartsAt = new(2, 0);

    public static readonly RetentionRule SecurityEvents = new(
        "securityEvents", "Sign-in and security activity", "Who signed in, from where, and failed attempts. What staff did is in the audit trail, which is kept.", SystemSettings.KeepSecurityEvents);

    public static readonly RetentionRule Notices = new(
        "notices", "Inbox notices", "Notices in people's inboxes, read or not.", SystemSettings.KeepNotices);

    public static readonly RetentionRule SignIns = new(
        "signIns", "Ended sign-ins and used links", "Devices no longer signed in, and emailed links and two-step checks that were used or have expired.", SystemSettings.KeepSignIns);

    public static readonly RetentionRule Messages = new(
        "messages", "Delivered background messages", "Internal messages the platform has finished with. Ones still waiting or failing are kept.", SystemSettings.KeepMessages);

    public static readonly IReadOnlyList<RetentionRule> All = [SecurityEvents, Notices, SignIns, Messages];

    /// <summary>The latest start of the nightly run at or before <paramref name="now"/>.</summary>
    public static DateTimeOffset LastStart(DateTimeOffset now)
    {
        var today = NairobiTime.At(NairobiTime.DateOf(now), StartsAt);
        return today <= now ? today : today.AddDays(-1);
    }
}

/// <param name="Removed">How many of each kind were removed, by rule key.</param>
public sealed record RetentionRun(DateTimeOffset At, IReadOnlyDictionary<string, int> Removed);

/// <param name="SettingKey">The setting to change to keep them for longer or shorter.</param>
/// <param name="RemovesBefore">Records from before this are old enough to remove now.</param>
/// <param name="OldEnough">How many are old enough now.</param>
public sealed record RetentionRuleView(
    string Key, string Name, string Description, string SettingKey, int Days, DateTimeOffset RemovesBefore, int OldEnough);

/// <param name="NextRunAt">Null while it is off.</param>
/// <param name="LastRun">Null if it has never run.</param>
public sealed record RetentionView(
    bool Enabled, Guid? ChangedBy, DateTimeOffset? ChangedAt, DateTimeOffset? NextRunAt, RetentionRun? LastRun, IReadOnlyList<RetentionRuleView> Rules);

public interface IRetentionStore
{
    /// <summary>How many of these records are from before <paramref name="cutoff"/>.</summary>
    Task<int> CountAsync(RetentionRule rule, DateTimeOffset cutoff, CancellationToken cancellationToken);

    Task<RetentionRun?> LastRunAsync(CancellationToken cancellationToken);
}

internal static class RetentionViews
{
    public static async Task<RetentionView> OfAsync(
        SystemSetting? stored, IRetentionStore store, IPlatformConfiguration platform, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settings = await platform.CurrentAsync(cancellationToken);
        var rules = new List<RetentionRuleView>();
        foreach (var rule in RetentionRules.All)
        {
            var days = settings[rule.Period];
            var cutoff = now.AddDays(-days);
            rules.Add(new RetentionRuleView(rule.Key, rule.Name, rule.Description, rule.Period.Key, days, cutoff, await store.CountAsync(rule, cutoff, cancellationToken)));
        }

        var enabled = stored?.Value == 1;
        return new RetentionView(
            enabled, stored?.ChangedBy, stored?.ChangedAt, enabled ? RetentionRules.LastStart(now).AddDays(1) : null, await store.LastRunAsync(cancellationToken), rules);
    }
}

/// <summary>Whether the clean-up is on, when it last ran, and how many records are old enough to go.</summary>
public sealed record GetRetention : IQuery<RetentionView>;

internal sealed class GetRetentionHandler(IPlatformConfigurationRepository repository, IPlatformConfiguration platform, IRetentionStore store, IClock clock)
    : IQueryHandler<GetRetention, RetentionView>
{
    public async Task<Result<RetentionView>> Handle(GetRetention query, CancellationToken cancellationToken)
    {
        var stored = (await repository.SettingsAsync(cancellationToken)).SingleOrDefault(s => s.Key == RetentionRules.Switch);
        return await RetentionViews.OfAsync(stored, store, platform, clock.UtcNow, cancellationToken);
    }
}

/// <summary>Turns the nightly clean-up on or off. Turned on, it first runs the next night, so there is time to turn it off again.</summary>
[Audited("retention.set")]
public sealed record SetRetention(bool Enabled) : ICommand<RetentionView>;

internal sealed class SetRetentionHandler(
    IPlatformConfigurationRepository repository, IPlatformConfiguration platform, IRetentionStore store, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<SetRetention, RetentionView>
{
    public async Task<Result<RetentionView>> Handle(SetRetention command, CancellationToken cancellationToken)
    {
        var setting = await repository.SettingAsync(RetentionRules.Switch, cancellationToken);
        var before = setting.Value == 1;
        if (setting.Set(command.Enabled ? 1 : null, user.RequiredUserId, clock.UtcNow))
        {
            audit.Record("retention.set", nameof(SystemSetting), setting.Key, new { Enabled = before }, new { command.Enabled });
        }

        return await RetentionViews.OfAsync(setting, store, platform, clock.UtcNow, cancellationToken);
    }
}
