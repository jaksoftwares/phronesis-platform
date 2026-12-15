using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Classes;
using Phronesis.Domain.Classes;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Classes;

internal sealed class EarningsRatesConfiguration : IEntityTypeConfiguration<EarningsRates>
{
    public void Configure(EntityTypeBuilder<EarningsRates> builder)
    {
        builder.ToTable("earnings_rates", Schemas.Classes);
        builder.HasKey(r => r.Id);
        builder.Property(r => r.OneToOnePerHour).HasPrecision(19, 4);
        builder.Property(r => r.GroupPerHour).HasPrecision(19, 4);
        builder.Property(r => r.GroupPerLearnerHour).HasPrecision(19, 4);
        builder.Property(r => r.PlatformFeePercent).HasPrecision(19, 4);
        builder.HasIndex(r => r.EffectiveFrom);
    }
}

internal sealed class TeacherEarningConfiguration : IEntityTypeConfiguration<TeacherEarning>
{
    public void Configure(EntityTypeBuilder<TeacherEarning> builder)
    {
        builder.ToTable("teacher_earnings", Schemas.Classes);
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Kind).HasConversion<string>().HasMaxLength(20);
        builder.Property(e => e.ClassKind).HasConversion<string>().HasMaxLength(20);
        builder.Property(e => e.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(e => e.Gross).HasPrecision(19, 4);
        builder.Property(e => e.Fee).HasPrecision(19, 4);
        builder.Property(e => e.Net).HasPrecision(19, 4);
        builder.Property(e => e.Note).HasMaxLength(200);
        builder.Ignore(e => e.IsOpen);

        // One session line per session; adjustments come on top.
        builder.HasIndex(e => e.SessionId).IsUnique().HasFilter("kind = 'Session'");
        builder.HasIndex(e => new { e.TeacherUserId, e.Status, e.SessionStartsAt });
        builder.HasIndex(e => e.PayoutId);
    }
}

internal sealed class TeacherPayoutConfiguration : IEntityTypeConfiguration<TeacherPayout>
{
    public void Configure(EntityTypeBuilder<TeacherPayout> builder)
    {
        builder.ToTable("teacher_payouts", Schemas.Classes);
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Amount).HasPrecision(19, 4);
        builder.Property(p => p.Reference).HasMaxLength(TeacherPayout.MaxReferenceLength);
        builder.Property(p => p.Note).HasMaxLength(TeacherPayout.MaxNoteLength);
        builder.HasIndex(p => new { p.TeacherUserId, p.PaidOn });
    }
}

internal sealed class EfEarningsRepository(PhronesisDbContext db) : IEarningsRepository
{
    public void Add(EarningsRates rates) => db.Add(rates);

    public void Add(TeacherEarning earning) => db.Add(earning);

    public void Add(TeacherPayout payout) => db.Add(payout);

    public async Task<EarningsRates?> RatesForAsync(DateTimeOffset at, CancellationToken cancellationToken) =>
        await db.Set<EarningsRates>().AsNoTracking().Where(r => r.EffectiveFrom <= at).OrderByDescending(r => r.EffectiveFrom).FirstOrDefaultAsync(cancellationToken)
        ?? await db.Set<EarningsRates>().AsNoTracking().OrderBy(r => r.EffectiveFrom).FirstOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<EarningsRates>> RatesHistoryAsync(CancellationToken cancellationToken) =>
        await db.Set<EarningsRates>().AsNoTracking().OrderByDescending(r => r.EffectiveFrom).Take(100).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<TeacherEarning>> SessionLinesAsync(Guid sessionId, CancellationToken cancellationToken) =>
        await db.Set<TeacherEarning>().Where(e => e.SessionId == sessionId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<TeacherEarning>> PendingAsync(CancellationToken cancellationToken) =>
        await db.Set<TeacherEarning>().Where(e => e.Status == EarningStatus.Pending).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<TeacherEarning>> OwedAsync(Guid teacherUserId, DateTimeOffset before, CancellationToken cancellationToken) =>
        await db.Set<TeacherEarning>().FromSql($"""
            SELECT * FROM classes.teacher_earnings
            WHERE teacher_user_id = {teacherUserId} AND status = 'Earned' AND session_starts_at < {before}
            FOR UPDATE
            """).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<TeacherEarning>> LinesAsync(Guid teacherUserId, int limit, CancellationToken cancellationToken) =>
        await db.Set<TeacherEarning>().AsNoTracking().Where(e => e.TeacherUserId == teacherUserId)
            .OrderByDescending(e => e.SessionStartsAt).ThenBy(e => e.Kind).Take(limit).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<TeacherPayout>> PayoutsAsync(Guid? teacherUserId, int limit, CancellationToken cancellationToken) =>
        await db.Set<TeacherPayout>().AsNoTracking().Where(p => teacherUserId == null || p.TeacherUserId == teacherUserId)
            .OrderByDescending(p => p.RecordedAt).Take(limit).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<(Guid TeacherUserId, decimal Owed, int OwedLines, int Pending, decimal Paid, DateOnly? LastPaidOn)>> BalancesAsync(CancellationToken cancellationToken)
    {
        var lines = await db.Set<TeacherEarning>().AsNoTracking()
            .GroupBy(e => e.TeacherUserId)
            .Select(g => new
            {
                Teacher = g.Key,
                Owed = g.Where(e => e.Status == EarningStatus.Earned).Sum(e => e.Net),
                OwedLines = g.Count(e => e.Status == EarningStatus.Earned),
                Pending = g.Count(e => e.Status == EarningStatus.Pending),
            })
            .ToListAsync(cancellationToken);
        var paid = (await db.Set<TeacherPayout>().AsNoTracking()
                .GroupBy(p => p.TeacherUserId)
                .Select(g => new { Teacher = g.Key, Paid = g.Sum(p => p.Amount), Last = g.Max(p => p.PaidOn) })
                .ToListAsync(cancellationToken))
            .ToDictionary(p => p.Teacher);
        return lines.Select(l => (
            l.Teacher, l.Owed, l.OwedLines, l.Pending,
            paid.TryGetValue(l.Teacher, out var p) ? p.Paid : 0m,
            paid.TryGetValue(l.Teacher, out var q) ? q.Last : (DateOnly?)null)).ToList();
    }
}
