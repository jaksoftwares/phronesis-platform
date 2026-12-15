using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Access;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Identity;
using Phronesis.Domain.Notifications;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Assessments;
using Phronesis.Infrastructure.Email.Templates;
using Phronesis.Infrastructure.Identity;
using Phronesis.Infrastructure.Persistence;
using AppRoles = Phronesis.Application.Authorization.Roles;
using EmailAddress = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Infrastructure.Notifications;

internal sealed class AnnouncementConfiguration : IEntityTypeConfiguration<Announcement>
{
    public void Configure(EntityTypeBuilder<Announcement> builder)
    {
        builder.ToTable("announcements", Schemas.Comms);
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Title).HasMaxLength(Announcement.MaxTitleLength);
        builder.Property(a => a.Body).HasMaxLength(Announcement.MaxBodyLength);
        builder.Property(a => a.Groups).AsJson<IReadOnlyList<AnnouncementGroup>>("groups", []);
        builder.Property(a => a.Grades).AsJson<IReadOnlyList<int>>("grades", []);
        builder.Property(a => a.Status).HasConversion<string>().HasMaxLength(20);
        builder.Ignore(a => a.Audience);
        builder.HasIndex(a => new { a.Status, a.PublishAt });
        builder.HasIndex(a => a.UpdatedAt);
    }
}

internal sealed class AnnouncementRecipientConfiguration : IEntityTypeConfiguration<AnnouncementRecipient>
{
    public void Configure(EntityTypeBuilder<AnnouncementRecipient> builder)
    {
        builder.ToTable("announcement_recipients", Schemas.Comms);
        builder.HasKey(r => new { r.AnnouncementId, r.UserId });
        builder.HasIndex(r => r.UserId);
        builder.HasOne<Announcement>().WithMany().HasForeignKey(r => r.AnnouncementId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class EfAnnouncementRepository(PhronesisDbContext db) : IAnnouncementRepository
{
    public void Add(Announcement announcement) => db.Add(announcement);

    public Task<Announcement?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<Announcement>().SingleOrDefaultAsync(a => a.Id == id, cancellationToken);

    public async Task<PagedResult<Announcement>> ListAsync(AnnouncementStatus? status, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<Announcement>().AsNoTracking().Where(a => status == null || a.Status == status);
        var total = await query.LongCountAsync(cancellationToken);
        var items = await query.OrderByDescending(a => a.UpdatedAt).ThenByDescending(a => a.Id).Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<Announcement>(items, page.Page, page.Size, total);
    }

    public async Task<IReadOnlyList<Announcement>> DueAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Set<Announcement>().Where(a => a.Status == AnnouncementStatus.Scheduled && a.PublishAt <= now).ToListAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, AnnouncementReach>> ReachAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        await db.Set<AnnouncementRecipient>().AsNoTracking()
            .Where(r => ids.Contains(r.AnnouncementId))
            .GroupBy(r => r.AnnouncementId)
            .Select(g => new { g.Key, Recipients = g.Count(), Read = g.Count(r => r.ReadAt != null) })
            .ToDictionaryAsync(x => x.Key, x => new AnnouncementReach(x.Recipients, x.Read), cancellationToken);

    public async Task<PagedResult<(Announcement Announcement, DateTimeOffset? ReadAt)>> MineAsync(
        Guid userId, DateTimeOffset now, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<AnnouncementRecipient>().AsNoTracking().Where(r => r.UserId == userId)
            .Join(Showing(now).AsNoTracking(), r => r.AnnouncementId, a => a.Id, (r, a) => new { Announcement = a, r.ReadAt });
        var total = await query.LongCountAsync(cancellationToken);
        var items = await query.OrderByDescending(x => x.Announcement.PublishedAt).ThenByDescending(x => x.Announcement.Id)
            .Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<(Announcement, DateTimeOffset?)>(items.Select(x => (x.Announcement, x.ReadAt)).ToList(), page.Page, page.Size, total);
    }

    public async Task<(Announcement Announcement, AnnouncementRecipient Recipient)?> FindMineAsync(
        Guid userId, Guid id, DateTimeOffset now, CancellationToken cancellationToken) =>
        await Showing(now).AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, cancellationToken) is { } announcement
        && await db.Set<AnnouncementRecipient>().FirstOrDefaultAsync(r => r.AnnouncementId == id && r.UserId == userId, cancellationToken) is { } recipient
            ? (announcement, recipient)
            : null;

    private IQueryable<Announcement> Showing(DateTimeOffset now) =>
        db.Set<Announcement>().Where(a => a.Status == AnnouncementStatus.Published && (a.ShowUntil == null || a.ShowUntil > now));
}

/// <summary>
/// Resolves an audience to active accounts. Groups are the people holding the learner, guardian or teacher role, or any
/// staff role. Grades narrow learners by their grade, guardians by an actively linked learner's grade and teachers by
/// the grades they are approved to teach. A class narrows to learners with a confirmed or scheduled place in it, the
/// guardians who booked those places and its teacher.
/// </summary>
internal sealed class EfAnnouncementAudience(PhronesisDbContext db) : IAnnouncementAudience
{
    public async Task<int> CountAsync(AnnouncementAudience audience, CancellationToken cancellationToken) =>
        (await UserIdsAsync(audience, cancellationToken)).Count;

    public Task<string?> ClassTitleAsync(Guid classId, CancellationToken cancellationToken) =>
        db.Set<ClassOffering>().AsNoTracking().Where(o => o.Id == classId).Select(o => (string?)o.Title).FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<(Guid UserId, EmailAddress Email)>> RecordRecipientsAsync(Announcement announcement, CancellationToken cancellationToken)
    {
        var ids = (await UserIdsAsync(announcement.Audience, cancellationToken)).ToArray();
        if (ids.Length > 0)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO comms.announcement_recipients (announcement_id, user_id)
                SELECT {announcement.Id}, id FROM unnest({ids}) AS id
                ON CONFLICT DO NOTHING
                """,
                cancellationToken);
        }

        var recipients = await (
            from r in db.Set<AnnouncementRecipient>().AsNoTracking()
            join u in db.Set<User>().AsNoTracking() on r.UserId equals u.Id
            where r.AnnouncementId == announcement.Id
            select new { u.Id, u.Email, u.DisplayName }).ToListAsync(cancellationToken);
        return recipients.Select(u => (u.Id, new EmailAddress(u.Email, u.DisplayName))).ToList();
    }

    private async Task<HashSet<Guid>> UserIdsAsync(AnnouncementAudience audience, CancellationToken cancellationToken)
    {
        var ids = new HashSet<Guid>();
        var groups = audience.Groups;
        if (audience.ClassId is { } classId)
        {
            var places = await db.Set<ClassBooking>().AsNoTracking()
                .Where(b => b.OfferingId == classId && (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.Scheduled))
                .Select(b => new { b.LearnerUserId, b.BookedByUserId, b.TeacherUserId })
                .ToListAsync(cancellationToken);
            if (groups.Contains(AnnouncementGroup.Learners))
            {
                ids.UnionWith(places.Select(p => p.LearnerUserId));
            }

            if (groups.Contains(AnnouncementGroup.Guardians))
            {
                ids.UnionWith(places.Where(p => p.BookedByUserId != p.LearnerUserId).Select(p => p.BookedByUserId));
            }

            if (groups.Contains(AnnouncementGroup.Teachers))
            {
                ids.UnionWith(places.Select(p => p.TeacherUserId));
                if (await db.Set<ClassOffering>().AsNoTracking().Where(o => o.Id == classId).Select(o => o.TeacherUserId).FirstOrDefaultAsync(cancellationToken) is { } teacher)
                {
                    ids.Add(teacher);
                }
            }
        }
        else
        {
            var grades = audience.Grades.ToArray();
            if (groups.Contains(AnnouncementGroup.Learners))
            {
                var learners = HoldersOf(AppRoles.Learner.Key);
                if (grades.Length > 0)
                {
                    learners = learners.Where(id => db.Set<LearnerProfile>().Any(p => p.UserId == id && grades.Contains(p.Grade)));
                }

                ids.UnionWith(await learners.ToListAsync(cancellationToken));
            }

            if (groups.Contains(AnnouncementGroup.Guardians))
            {
                var guardians = HoldersOf(AppRoles.Guardian.Key);
                if (grades.Length > 0)
                {
                    guardians = guardians.Where(id => (
                        from l in db.Set<GuardianLink>()
                        join p in db.Set<LearnerProfile>() on l.LearnerId equals p.Id
                        where l.GuardianUserId == id && l.Status == LinkStatus.Active && grades.Contains(p.Grade)
                        select l.Id).Any());
                }

                ids.UnionWith(await guardians.ToListAsync(cancellationToken));
            }

            if (groups.Contains(AnnouncementGroup.Teachers))
            {
                var teachers = await HoldersOf(AppRoles.Teacher.Key).ToListAsync(cancellationToken);
                if (grades.Length > 0)
                {
                    // Competences are a JSON document per teacher: few enough to check here.
                    var approved = (await db.Set<TeacherProfile>().AsNoTracking().Where(t => teachers.Contains(t.UserId)).ToListAsync(cancellationToken))
                        .Where(t => t.Competences.Any(c => grades.Contains(c.Grade)))
                        .Select(t => t.UserId)
                        .ToHashSet();
                    teachers = teachers.Where(approved.Contains).ToList();
                }

                ids.UnionWith(teachers);
            }

            if (groups.Contains(AnnouncementGroup.Staff))
            {
                ids.UnionWith(await (
                    from a in db.Set<RoleAssignment>()
                    join r in db.Set<Role>() on a.RoleId equals r.Id
                    where r.Kind == RoleKind.Staff
                    select a.UserId).ToListAsync(cancellationToken));
            }
        }

        if (ids.Count == 0)
        {
            return ids;
        }

        var candidates = ids.ToArray();
        return (await db.Set<User>().AsNoTracking().Where(u => candidates.Contains(u.Id) && u.Status == AccountStatus.Active).Select(u => u.Id)
            .ToListAsync(cancellationToken)).ToHashSet();
    }

    private IQueryable<Guid> HoldersOf(string roleKey) =>
        from a in db.Set<RoleAssignment>()
        join r in db.Set<Role>() on a.RoleId equals r.Id
        where r.Key == roleKey
        select a.UserId;
}

internal sealed class RazorAnnouncementEmails(IEmailRenderer renderer, IEmailSender sender, IOptions<WebOptions> web) : IAnnouncementEmails
{
    public async Task SendAsync(EmailAddress to, Announcement announcement, CancellationToken cancellationToken) =>
        await sender.SendAsync(await renderer.RenderAsync<AnnouncementTemplate>(to, announcement.Title, new Dictionary<string, object?>
        {
            [nameof(AnnouncementTemplate.Name)] = to.DisplayName,
            [nameof(AnnouncementTemplate.Title)] = announcement.Title,
            [nameof(AnnouncementTemplate.Body)] = announcement.Body,
            [nameof(AnnouncementTemplate.Link)] = web.Value.BaseUrl + AnnouncementErrors.PathOf(announcement.Id),
        }), cancellationToken);
}

/// <summary>Publishes scheduled announcements when their time comes, checking every minute.</summary>
internal sealed partial class AnnouncementSchedule(IServiceScopeFactory scopes, ILogger<AnnouncementSchedule> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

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
                    var result = await scope.ServiceProvider.GetRequiredService<ICommandHandler<PublishDueAnnouncements, int>>()
                        .Handle(new PublishDueAnnouncements(), stoppingToken);
                    if (result is { IsSuccess: true, Value: > 0 })
                    {
                        LogPublished(result.Value);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Published {Count} scheduled announcements")]
    private partial void LogPublished(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Publishing scheduled announcements failed; trying again next run")]
    private partial void LogFailed(Exception exception);
}
