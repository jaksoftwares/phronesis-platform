using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Classes;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Commerce;
using Phronesis.Domain.Content;
using Phronesis.Domain.People;
using Phronesis.Domain.Safeguarding;
using Phronesis.Infrastructure.Assessments;
using Phronesis.Infrastructure.Commerce;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Classes;

internal sealed class ClassOfferingConfiguration : IEntityTypeConfiguration<ClassOffering>
{
    public void Configure(EntityTypeBuilder<ClassOffering> builder)
    {
        builder.ToTable("offerings", Schemas.Classes);
        builder.HasKey(o => o.Id);
        builder.Property(o => o.Kind).HasConversion<string>().HasMaxLength(20);
        builder.Property(o => o.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(o => o.Title).HasMaxLength(ClassOffering.MaxTitleLength);
        builder.Property(o => o.Description).HasMaxLength(ClassOffering.MaxDescriptionLength);
        builder.Property(o => o.SubjectCode).HasMaxLength(40);
        builder.Property(o => o.TopicIds).AsJson<IReadOnlyList<Guid>>("topic_ids", []);
        builder.Property(o => o.MaterialIds).AsJson<IReadOnlyList<Guid>>("material_ids", []);
        builder.Ignore(o => o.IsPublished);
        builder.HasIndex(o => new { o.Status, o.Grade, o.SubjectCode });
        builder.HasIndex(o => o.TeacherUserId);
    }
}

internal sealed class EfClassOfferingRepository(PhronesisDbContext db) : IClassOfferingRepository
{
    public void Add(ClassOffering offering) => db.Add(offering);

    public Task<ClassOffering?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<ClassOffering>().SingleOrDefaultAsync(o => o.Id == id, cancellationToken);

    public async Task<IReadOnlyList<ClassOffering>> ListAsync(ClassOfferingFilter filter, CancellationToken cancellationToken)
    {
        var query = db.Set<ClassOffering>().AsNoTracking();
        if (filter.Status is { } status)
        {
            query = query.Where(o => o.Status == status);
        }

        if (filter.Kind is { } kind)
        {
            query = query.Where(o => o.Kind == kind);
        }

        if (filter.TeacherUserId is { } teacher)
        {
            query = query.Where(o => o.TeacherUserId == teacher);
        }

        if (filter.Search is { } search)
        {
            var pattern = $"%{StoreSearch.Escape(search)}%";
            query = query.Where(o => EF.Functions.ILike(o.Title, pattern, "\\"));
        }

        return await query.OrderByDescending(o => o.CreatedAt).Take(500).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ClassOffering>> FindManyAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Distinct().ToList();
        return wanted.Count == 0 ? [] : await db.Set<ClassOffering>().AsNoTracking().Where(o => wanted.Contains(o.Id)).ToListAsync(cancellationToken);
    }

    public async Task<PagedResult<ClassOffering>> BrowseAsync(ClassQuery q, PageRequest page, DateTimeOffset at, CancellationToken cancellationToken)
    {
        var query = Offered(at);
        if (q.Grade is { } grade)
        {
            query = query.Where(o => o.Grade == grade);
        }

        if (q.Subject is { } subject)
        {
            query = query.Where(o => o.SubjectCode == subject);
        }

        if (q.Kind is { } kind)
        {
            query = query.Where(o => o.Kind == kind);
        }

        if (q.TeacherUserId is { } teacher)
        {
            query = query.Where(o => o.TeacherUserId == teacher);
        }

        var total = await query.LongCountAsync(cancellationToken);
        var items = await query.OrderByDescending(o => o.PublishedAt).ThenByDescending(o => o.Id).Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<ClassOffering>(items, page.Page, page.Size, total);
    }

    public Task<ClassOffering?> FindOfferedAsync(Guid id, DateTimeOffset at, CancellationToken cancellationToken) =>
        Offered(at).SingleOrDefaultAsync(o => o.Id == id, cancellationToken);

    /// <summary>
    /// Published, with a teacher who may teach at <paramref name="at"/>: active, holding a current Teacher Arena licence
    /// (a suspended, restricted or unlicensed teacher's classes drop out until that changes).
    /// </summary>
    private IQueryable<ClassOffering> Offered(DateTimeOffset at)
    {
        const string licence = EntitlementCatalogue.TeacherArena;
        return db.Set<ClassOffering>().AsNoTracking().Where(o =>
            o.Status == ClassOfferingStatus.Published
            && db.Set<TeacherProfile>().Any(t => t.UserId == o.TeacherUserId && t.Status == TeacherStatus.Active)
            && !db.Set<Restriction>().Any(r => r.UserId == o.TeacherUserId && r.Kind == RestrictionKind.Teaching && r.LiftedAt == null
                && (r.EndsAt == null || r.EndsAt > at))
            && db.Set<Entitlement>().Any(e => e.UserId == o.TeacherUserId && e.Key == licence && e.RevokedAt == null && e.SuspendedAt == null
                && e.StartsAt <= at && (e.EndsAt == null || e.EndsAt > at)));
    }
}

internal sealed class EfClassTeachers(PhronesisDbContext db) : IClassTeachers
{
    public async Task<IReadOnlyList<ClassTeacher>> QualifiedAsync(int grade, string subjectCode, DateTimeOffset at, CancellationToken cancellationToken)
    {
        // Competences are stored as JSON on the profile, so the subject is matched here; active teachers are few.
        var active = await db.Set<TeacherProfile>().AsNoTracking().Where(t => t.Status == TeacherStatus.Active).ToListAsync(cancellationToken);
        var ids = active.Where(t => t.CanTeach && t.Competences.Any(c => c.Grade == grade && c.SubjectCode == subjectCode)).Select(t => t.UserId).ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var licence = EntitlementCatalogue.TeacherArena;
        var licensed = await db.Set<Entitlement>().AsNoTracking()
            .Where(e => ids.Contains(e.UserId) && e.Key == licence && e.RevokedAt == null && e.SuspendedAt == null
                && e.StartsAt <= at && (e.EndsAt == null || e.EndsAt > at))
            .Select(e => e.UserId).Distinct().ToListAsync(cancellationToken);
        return await db.Set<Domain.Identity.User>().AsNoTracking()
            .Where(u => licensed.Contains(u.Id) && !db.Set<Restriction>().Any(r => r.UserId == u.Id && r.Kind == RestrictionKind.Teaching && r.LiftedAt == null
                && (r.EndsAt == null || r.EndsAt > at)))
            .OrderBy(u => u.DisplayName)
            .Select(u => new ClassTeacher(u.Id, u.DisplayName))
            .ToListAsync(cancellationToken);
    }
}

internal sealed class EfClassMaterials(PhronesisDbContext db) : IClassMaterials
{
    public async Task<IReadOnlyList<Resource>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        ids.Count == 0
            ? []
            : await db.Set<Resource>().AsNoTracking().Include(r => r.Versions).AsSplitQuery()
                .Where(r => ids.Contains(r.Id)).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Resource>> SearchAsync(string? search, int limit, CancellationToken cancellationToken)
    {
        var types = ClassMaterialTypes.Linkable.ToArray();
        var query = db.Set<Resource>().AsNoTracking().Include(r => r.Versions).AsSplitQuery()
            .Where(r => types.Contains(r.Type) && r.PublishedVersion != null && r.Status != ResourceStatus.Archived);
        if (search is not null)
        {
            var pattern = $"%{StoreSearch.Escape(search)}%";
            var number = search.TrimStart('R', 'r') is var digits && int.TryParse(digits, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : (int?)null;
            query = query.Where(r => EF.Functions.ILike(r.Title, pattern, "\\") || r.Number == number);
        }

        return await query.OrderByDescending(r => r.Number).Take(limit).ToListAsync(cancellationToken);
    }
}

internal sealed class TeacherAvailabilityConfiguration : IEntityTypeConfiguration<TeacherAvailability>
{
    public void Configure(EntityTypeBuilder<TeacherAvailability> builder)
    {
        builder.ToTable("teacher_availability", Schemas.Classes);
        builder.HasKey(a => a.Id);
        builder.HasIndex(a => a.TeacherUserId).IsUnique();
        builder.Property(a => a.Weekly).AsJson<IReadOnlyList<WeeklyAvailability>>("weekly", []);
        builder.Property(a => a.Overrides).AsJson<IReadOnlyList<DateOverride>>("overrides", []);
        builder.Property(a => a.Blocks).AsJson<IReadOnlyList<BlockedPeriod>>("blocks", []);
    }
}

internal sealed class EfTeacherAvailabilityRepository(PhronesisDbContext db) : ITeacherAvailabilityRepository, ITeacherAvailabilityLock
{
    public async Task<TeacherAvailability?> LockAsync(Guid teacherUserId, CancellationToken cancellationToken) =>
        await db.Set<TeacherAvailability>()
            .FromSql($"SELECT * FROM classes.teacher_availability WHERE teacher_user_id = {teacherUserId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

    public void Add(TeacherAvailability availability) => db.Add(availability);

    public Task<TeacherAvailability?> FindAsync(Guid teacherUserId, CancellationToken cancellationToken) =>
        db.Set<TeacherAvailability>().SingleOrDefaultAsync(a => a.TeacherUserId == teacherUserId, cancellationToken);
}

internal sealed class ClassSessionConfiguration : IEntityTypeConfiguration<ClassSession>
{
    public void Configure(EntityTypeBuilder<ClassSession> builder)
    {
        // The last line of defence against overbooking: no more seats than places, whatever the code does.
        builder.ToTable("class_sessions", Schemas.Classes, t => t.HasCheckConstraint("ck_class_sessions_seats", "seats_taken >= 0 AND seats_taken <= capacity"));
        builder.HasIndex(x => x.StartsAt);
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Kind).HasConversion<string>().HasMaxLength(20);
        builder.Property(s => s.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(s => s.MeetLink).HasMaxLength(MeetLinks.MaxLength);
        builder.Property(s => s.Notes).HasMaxLength(ClassSession.MaxNotesLength);
        builder.Ignore(s => s.SeatsLeft);
        builder.HasIndex(s => new { s.OfferingId, s.StartsAt });
        builder.HasIndex(s => new { s.TeacherUserId, s.StartsAt });
    }
}

internal sealed class ClassBookingConfiguration : IEntityTypeConfiguration<ClassBooking>
{
    public void Configure(EntityTypeBuilder<ClassBooking> builder)
    {
        builder.ToTable("bookings", Schemas.Booking);
        builder.HasIndex(x => x.StartsAt);
        builder.HasKey(b => b.Id);
        builder.Property(b => b.Kind).HasConversion<string>().HasMaxLength(20);
        builder.Property(b => b.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(b => b.CancelledBy).HasConversion<string>().HasMaxLength(20);
        builder.Property(b => b.Note).HasMaxLength(ClassBooking.MaxNoteLength);
        builder.Property(b => b.CancelReason).HasMaxLength(ClassBooking.MaxReasonLength);
        builder.Property(b => b.CreditReference).HasMaxLength(Entitlement.MaxReferenceLength);
        builder.Property(b => b.Attendance).HasConversion<string>().HasMaxLength(20);
        builder.Property(b => b.FeedbackComment).HasMaxLength(ClassBooking.MaxFeedbackLength);
        builder.Ignore(b => b.IsActive);
        builder.Ignore(b => b.CreditTag);

        // A learner holds at most one place in a session.
        builder.HasIndex(b => new { b.SessionId, b.LearnerUserId }).IsUnique().HasFilter("status IN ('Requested', 'Confirmed', 'Scheduled')");
        builder.HasIndex(b => new { b.LearnerUserId, b.StartsAt });
        builder.HasIndex(b => new { b.BookedByUserId, b.StartsAt });
        builder.HasIndex(b => new { b.TeacherUserId, b.StartsAt });
        builder.HasIndex(b => new { b.Status, b.ExpiresAt });
    }
}

internal sealed class EfClassSessionRepository(PhronesisDbContext db) : IClassSessionRepository
{
    public void Add(ClassSession session) => db.Add(session);

    public Task<ClassSession?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<ClassSession>().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    public async Task<IReadOnlyList<ClassSession>> FindManyAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.ToList();
        return await db.Set<ClassSession>().AsNoTracking().Where(s => wanted.Contains(s.Id)).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ClassSession>> DueForReminderAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken)
    {
        // last_reminder holds ClassReminder: 1 a day before, 2 two hours before, 3 fifteen minutes before.
        var (day, twoHours, quarter) = (now.AddHours(24), now.AddHours(2), now.AddMinutes(15));
        return await db.Set<ClassSession>().FromSql($"""
            SELECT * FROM classes.class_sessions
            WHERE status = 'Open' AND starts_at > {now} AND starts_at <= {day}
              AND (last_reminder < 1 OR (starts_at <= {twoHours} AND last_reminder < 2) OR (starts_at <= {quarter} AND last_reminder < 3))
            ORDER BY starts_at
            LIMIT {limit}
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);
    }

    public async Task<ClassSession?> LockAsync(Guid id, CancellationToken cancellationToken) =>
        await db.Set<ClassSession>().FromSql($"SELECT * FROM classes.class_sessions WHERE id = {id} FOR UPDATE").SingleOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<ClassSession>> ForOfferingAsync(Guid offeringId, DateTimeOffset from, bool includeCancelled, CancellationToken cancellationToken) =>
        await db.Set<ClassSession>().AsNoTracking()
            .Where(s => s.OfferingId == offeringId && s.StartsAt >= from && (includeCancelled || s.Status == ClassSessionStatus.Open))
            .OrderBy(s => s.StartsAt).Take(200).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<ClassSession>> TeacherSessionsAsync(Guid teacherUserId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
        await db.Set<ClassSession>().AsNoTracking()
            .Where(s => s.TeacherUserId == teacherUserId && s.Status == ClassSessionStatus.Open && s.StartsAt < to && from < s.EndsAt)
            .OrderBy(s => s.StartsAt).ToListAsync(cancellationToken);
}

internal sealed class EfClassBookingRepository(PhronesisDbContext db) : IClassBookingRepository
{
    private static readonly BookingStatus[] Active = [BookingStatus.Requested, BookingStatus.Confirmed, BookingStatus.Scheduled];

    public void Add(ClassBooking booking) => db.Add(booking);

    public Task<ClassBooking?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<ClassBooking>().SingleOrDefaultAsync(b => b.Id == id, cancellationToken);

    public async Task<IReadOnlyList<ClassBooking>> LearnerActiveAsync(Guid learnerUserId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
        await db.Set<ClassBooking>().AsNoTracking()
            .Where(b => b.LearnerUserId == learnerUserId && Active.Contains(b.Status) && b.StartsAt < to && from < b.EndsAt)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<ClassBooking>> MineAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.Set<ClassBooking>().AsNoTracking()
            .Where(b => b.LearnerUserId == userId || b.BookedByUserId == userId)
            .OrderByDescending(b => b.StartsAt).Take(200).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<ClassBooking>> ForTeacherAsync(Guid teacherUserId, BookingStatus? status, CancellationToken cancellationToken) =>
        await db.Set<ClassBooking>().AsNoTracking()
            .Where(b => b.TeacherUserId == teacherUserId && (status == null || b.Status == status))
            .OrderByDescending(b => b.StartsAt).Take(200).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<ClassBooking>> ActiveForSessionAsync(Guid sessionId, CancellationToken cancellationToken) =>
        await db.Set<ClassBooking>().Where(b => b.SessionId == sessionId && Active.Contains(b.Status)).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<ClassBooking>> ForSessionAsync(Guid sessionId, CancellationToken cancellationToken) =>
        await db.Set<ClassBooking>().AsNoTracking().Where(b => b.SessionId == sessionId).OrderBy(b => b.RequestedAt).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<ClassBooking>> InSessionAsync(Guid sessionId, CancellationToken cancellationToken) =>
        await db.Set<ClassBooking>().Where(b => b.SessionId == sessionId).OrderBy(b => b.RequestedAt).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<ClassBooking>> LapsedAsync(DateTimeOffset at, int limit, CancellationToken cancellationToken) =>
        await db.Set<ClassBooking>()
            .Where(b => b.Status == BookingStatus.Requested && b.ExpiresAt <= at)
            .OrderBy(b => b.ExpiresAt).Take(limit).ToListAsync(cancellationToken);
}

/// <summary>Every minute, ends class requests the teacher didn't confirm in time, freeing their times.</summary>
internal sealed partial class ClassTimekeeper(IServiceScopeFactory scopes, ILogger<ClassTimekeeper> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            do
            {
                var lapsed = await RunAsync(new LapseClassRequests(), "lapsing class requests", stoppingToken);
                if (lapsed > 0)
                {
                    LogLapsed(lapsed);
                }

                var reminded = await RunAsync(new SendClassReminders(), "sending class reminders", stoppingToken);
                if (reminded > 0)
                {
                    LogReminded(reminded);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping: a normal end, not a failure.
        }
    }

    /// <summary>Runs one command in its own scope (and transaction); a failure is logged and tried again next tick.</summary>
    private async Task<int> RunAsync<TCommand>(TCommand command, string what, CancellationToken stoppingToken)
        where TCommand : ICommand<int>
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, int>>().Handle(command, stoppingToken);
            return result.IsSuccess ? result.Value : 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailed(ex, what);
            return 0;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Lapsed {Count} unconfirmed class requests")]
    private partial void LogLapsed(int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sent reminders for {Count} class sessions")]
    private partial void LogReminded(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed {What}")]
    private partial void LogFailed(Exception ex, string what);
}
