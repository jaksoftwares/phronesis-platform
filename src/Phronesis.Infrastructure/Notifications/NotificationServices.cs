using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Notifications;
using Phronesis.Infrastructure.Email.Templates;
using Phronesis.Infrastructure.Identity;
using Phronesis.Infrastructure.Persistence;
using User = Phronesis.Domain.Identity.User;

namespace Phronesis.Infrastructure.Notifications;

internal sealed class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.ToTable("notifications", Schemas.Comms);
        builder.HasKey(n => n.Id);
        builder.Property(n => n.Topic).HasConversion<string>().HasMaxLength(20);
        builder.Property(n => n.Event).HasMaxLength(Notification.MaxEventLength);
        builder.Property(n => n.Key).HasMaxLength(Notification.MaxKeyLength);
        builder.Property(n => n.Title).HasMaxLength(Notification.MaxTitleLength);
        builder.Property(n => n.Message).HasMaxLength(Notification.MaxMessageLength);
        builder.Property(n => n.Path).HasMaxLength(Notification.MaxPathLength);
        builder.Property(n => n.Email).HasConversion<string>().HasMaxLength(20);
        builder.Ignore(n => n.IsRead);

        // One notice per person and occurrence: a retried event finds the first.
        builder.HasIndex(n => new { n.UserId, n.Key }).IsUnique();
        builder.HasIndex(n => new { n.UserId, n.CreatedAt });
        builder.HasIndex(n => new { n.UserId, n.CreatedAt }).HasFilter("read_at IS NULL").HasDatabaseName("ix_notifications_unread");
        builder.HasIndex(n => n.CreatedAt).HasFilter("email = 'Digest'").HasDatabaseName("ix_notifications_digest");
    }
}

internal sealed class NotificationPreferenceConfiguration : IEntityTypeConfiguration<NotificationPreference>
{
    public void Configure(EntityTypeBuilder<NotificationPreference> builder)
    {
        builder.ToTable("notification_preferences", Schemas.Comms);
        builder.HasKey(p => new { p.UserId, p.Topic });
        builder.Property(p => p.Topic).HasConversion<string>().HasMaxLength(20);
        builder.Property(p => p.Mode).HasConversion<string>().HasMaxLength(20);
    }
}

internal sealed class EfNotificationRepository(PhronesisDbContext db) : INotificationRepository
{
    public async Task<PagedResult<Notification>> MineAsync(Guid userId, bool unreadOnly, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<Notification>().AsNoTracking().Where(n => n.UserId == userId && (!unreadOnly || n.ReadAt == null));
        var total = await query.LongCountAsync(cancellationToken);
        var items = await query.OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id)
            .Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<Notification>(items, page.Page, page.Size, total);
    }

    public Task<int> UnreadCountAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Set<Notification>().CountAsync(n => n.UserId == userId && n.ReadAt == null, cancellationToken);

    public Task<Notification?> FindMineAsync(Guid userId, Guid id, CancellationToken cancellationToken) =>
        db.Set<Notification>().FirstOrDefaultAsync(n => n.Id == id && n.UserId == userId, cancellationToken);

    public Task MarkAllReadAsync(Guid userId, DateTimeOffset at, CancellationToken cancellationToken) =>
        db.Set<Notification>().Where(n => n.UserId == userId && n.ReadAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, at), cancellationToken);

    public Task MarkReadAtPathAsync(Guid userId, string path, DateTimeOffset at, CancellationToken cancellationToken) =>
        db.Set<Notification>().Where(n => n.UserId == userId && n.ReadAt == null && n.Path == path)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, at), cancellationToken);

    public async Task<IReadOnlyList<NotificationPreference>> PreferencesAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.Set<NotificationPreference>().Where(p => p.UserId == userId).ToListAsync(cancellationToken);

    public void Add(NotificationPreference preference) => db.Add(preference);
}

/// <summary>
/// Saves the notice first (unique per person and key), then sends its own email if the person gets the topic at once.
/// A retry finds the saved notice: it emails only if the email hasn't gone yet.
/// </summary>
internal sealed class Notifier(PhronesisDbContext db, IClock clock) : INotifier
{
    public async Task NotifyAsync(UserNotice notice, Func<CancellationToken, Task> email, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notice);
        ArgumentNullException.ThrowIfNull(email);

        var saved = await db.Set<Notification>().FirstOrDefaultAsync(n => n.UserId == notice.UserId && n.Key == notice.Key, cancellationToken);
        if (saved is null)
        {
            var address = await db.Set<User>().Where(u => u.Id == notice.UserId).Select(u => u.Email).FirstOrDefaultAsync(cancellationToken);
            if (address is null || User.IsErasedAddress(address))
            {
                // The account was deleted: it has no inbox.
                return;
            }

            var chosen = await db.Set<NotificationPreference>().AsNoTracking()
                .Where(p => p.UserId == notice.UserId && p.Topic == notice.Topic)
                .Select(p => (EmailMode?)p.Mode)
                .FirstOrDefaultAsync(cancellationToken);
            saved = Notification.Create(
                notice.UserId, notice.Topic, notice.Event, notice.Key, notice.Title, notice.Message, notice.Path,
                NotificationTopics.Effective(notice.Topic, chosen), clock.UtcNow);
            db.Add(saved);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Another delivery of the same event got there first; it sends the email.
                db.Entry(saved).State = EntityState.Detached;
                return;
            }
        }

        if (saved.Email != EmailDelivery.Pending)
        {
            return;
        }

        await email(cancellationToken);
        saved.MarkEmailed(clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>No SMS provider yet (P9.1): text messages are switched off and nothing is sent.</summary>
internal sealed class DisabledSmsSender : ISmsSender
{
    public bool IsEnabled => false;

    public Task SendAsync(string to, string text, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Sends daily digests: each day from the hour staff set (07:00 Nairobi time unless changed), everyone with notices waiting for a digest gets one email
/// listing them. Rows are claimed with <c>FOR UPDATE SKIP LOCKED</c>, so instances don't send the same digest twice; a
/// failed send rolls back and is tried again next run.
/// </summary>
internal sealed class DigestSender(PhronesisDbContext db, IEmailRenderer renderer, IEmailSender sender, IOptions<WebOptions> web, IPlatformConfiguration platform, IClock clock)
{
    private const int UsersPerRun = 50;
    private const int ItemsPerDigest = 50;

    /// <summary>Notices made before this are due in a digest now: the last time it was <paramref name="hour"/> o'clock in Nairobi.</summary>
    public static DateTimeOffset Cutoff(DateTimeOffset now, int hour)
    {
        var local = now.ToOffset(TimeSpan.FromHours(3));
        var today = new DateTimeOffset(local.Year, local.Month, local.Day, hour, 0, 0, TimeSpan.FromHours(3));
        return (local >= today ? today : today.AddDays(-1)).ToUniversalTime();
    }

    /// <summary>Sends the digests due; returns how many emails went.</summary>
    public async Task<int> SendDueAsync(CancellationToken cancellationToken)
    {
        var cutoff = Cutoff(clock.UtcNow, await platform.SettingAsync(SystemSettings.DigestHour, cancellationToken));
        var users = await db.Set<Notification>().AsNoTracking()
            .Where(n => n.Email == EmailDelivery.Digest && n.CreatedAt < cutoff)
            .Select(n => n.UserId).Distinct().Take(UsersPerRun).ToListAsync(cancellationToken);
        var sent = 0;
        foreach (var userId in users)
        {
            if (await SendOneAsync(userId, cutoff, cancellationToken))
            {
                sent++;
            }
        }

        return sent;
    }

    private async Task<bool> SendOneAsync(Guid userId, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var digest = EmailDelivery.Digest.ToString();
        var items = await db.Set<Notification>()
            .FromSql($"""
                SELECT * FROM comms.notifications
                WHERE user_id = {userId} AND email = {digest} AND created_at < {cutoff}
                ORDER BY created_at
                LIMIT {ItemsPerDigest}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(cancellationToken);
        if (items.Count == 0 || await db.Set<User>().AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken) is not { } user)
        {
            return false;
        }

        var baseUrl = web.Value.BaseUrl;
        var lines = items.Select(n => new DigestTemplate.Line(n.Title, n.Message, n.Path is null ? null : baseUrl + n.Path)).ToList();
        var subject = items.Count == 1 ? "Your Phronesis update: 1 new notice" : $"Your Phronesis update: {items.Count} new notices";
        await sender.SendAsync(await renderer.RenderAsync<DigestTemplate>(new EmailAddress(user.Email, user.DisplayName), subject, new Dictionary<string, object?>
        {
            [nameof(DigestTemplate.Name)] = user.DisplayName,
            [nameof(DigestTemplate.Lines)] = lines,
            [nameof(DigestTemplate.InboxLink)] = baseUrl + "/account/notifications",
            [nameof(DigestTemplate.SettingsLink)] = baseUrl + "/account/notifications/settings",
        }), cancellationToken);

        var at = clock.UtcNow;
        foreach (var item in items)
        {
            item.MarkDigested(at);
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}

/// <summary>Runs the daily digest every ten minutes; it only sends what is due, so most runs do nothing.</summary>
internal sealed partial class DigestSchedule(IServiceScopeFactory scopes, ILogger<DigestSchedule> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            do
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var sent = await scope.ServiceProvider.GetRequiredService<DigestSender>().SendDueAsync(stoppingToken);
                    if (sent > 0)
                    {
                        LogSent(sent);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogFailed(ex);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping: a normal end, not a failure.
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Sent {Count} notification digests")]
    private partial void LogSent(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sending notification digests failed; trying again next run")]
    private partial void LogFailed(Exception exception);
}
