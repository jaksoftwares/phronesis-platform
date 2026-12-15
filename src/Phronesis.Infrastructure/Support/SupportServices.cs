using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Support;
using Phronesis.Domain.Access;
using Phronesis.Domain.Identity;
using Phronesis.Domain.Support;
using Phronesis.Infrastructure.Assessments;
using Phronesis.Infrastructure.Email.Templates;
using Phronesis.Infrastructure.Identity;
using Phronesis.Infrastructure.Persistence;
using EmailAddress = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Infrastructure.Support;

internal sealed class SupportTicketConfiguration : IEntityTypeConfiguration<SupportTicket>
{
    public void Configure(EntityTypeBuilder<SupportTicket> builder)
    {
        builder.ToTable("tickets", Schemas.Support, t => t.HasCheckConstraint("ck_tickets_rating", "rating IS NULL OR rating BETWEEN 1 AND 5"));
        builder.HasKey(t => t.Id);
        builder.HasIndex(t => t.Number).IsUnique();
        builder.Property(t => t.Category).HasConversion<string>().HasMaxLength(20);
        builder.Property(t => t.Priority).HasConversion<string>().HasMaxLength(20);
        builder.Property(t => t.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(t => t.Subject).HasMaxLength(SupportTicket.MaxSubjectLength);
        builder.Property(t => t.PagePath).HasMaxLength(SupportTicket.MaxPagePathLength);
        builder.Property(t => t.EscalationReason).HasMaxLength(SupportTicket.MaxReasonLength);
        builder.Property(t => t.RatingComment).HasMaxLength(SupportTicket.MaxRatingCommentLength);
        builder.Ignore(t => t.Reference);
        builder.Ignore(t => t.IsFinished);
        builder.HasOne<User>().WithMany().HasForeignKey(t => t.RequesterUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(t => t.AssigneeUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasMany(t => t.Messages).WithOne().HasForeignKey(m => m.TicketId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(t => t.Messages).HasField("_messages").UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.HasIndex(t => new { t.RequesterUserId, t.LastActivityAt });
        builder.HasIndex(t => new { t.Status, t.FirstResponseDue });
        builder.HasIndex(t => t.AssigneeUserId);
    }
}

internal sealed class TicketMessageConfiguration : IEntityTypeConfiguration<TicketMessage>
{
    public void Configure(EntityTypeBuilder<TicketMessage> builder)
    {
        builder.ToTable("ticket_messages", Schemas.Support);
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Body).HasMaxLength(TicketMessage.MaxBodyLength);
        builder.Property(m => m.Attachments).AsJson<IReadOnlyList<TicketAttachment>>("attachments", []);
        builder.HasOne<User>().WithMany().HasForeignKey(m => m.AuthorUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(m => new { m.TicketId, m.CreatedAt });
    }
}

internal sealed class EfSupportTicketRepository(PhronesisDbContext db) : ISupportTicketRepository
{
    public const string NumberSequence = "ticket_numbers";

    private static readonly TicketStatus[] Finished = [TicketStatus.Resolved, TicketStatus.Closed];

    public void Add(SupportTicket ticket) => db.Add(ticket);

    public Task<long> NextNumberAsync(CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<long>($"SELECT nextval('{Schemas.Support}.{NumberSequence}') AS \"Value\"").SingleAsync(cancellationToken);

    public Task<SupportTicket?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<SupportTicket>().Include(t => t.Messages).SingleOrDefaultAsync(t => t.Id == id, cancellationToken);

    public async Task<PagedResult<SupportTicket>> MineAsync(Guid requesterUserId, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<SupportTicket>().AsNoTracking().Where(t => t.RequesterUserId == requesterUserId);
        var total = await query.LongCountAsync(cancellationToken);
        var items = await query.OrderByDescending(t => t.LastActivityAt).ThenByDescending(t => t.Number).Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<SupportTicket>(items, page.Page, page.Size, total);
    }

    public Task<int> OpenCountAsync(Guid requesterUserId, CancellationToken cancellationToken) =>
        db.Set<SupportTicket>().CountAsync(t => t.RequesterUserId == requesterUserId && !Finished.Contains(t.Status), cancellationToken);

    public async Task<PagedResult<SupportTicket>> QueueAsync(TicketQueueFilter filter, DateTimeOffset now, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<SupportTicket>().AsNoTracking();
        if (filter.Status is { } status)
        {
            query = query.Where(t => t.Status == status);
        }

        if (filter.Priority is { } priority)
        {
            query = query.Where(t => t.Priority == priority);
        }

        if (filter.Category is { } category)
        {
            query = query.Where(t => t.Category == category);
        }

        if (filter.Unassigned)
        {
            query = query.Where(t => t.AssigneeUserId == null);
        }
        else if (filter.AssigneeUserId is { } assignee)
        {
            query = query.Where(t => t.AssigneeUserId == assignee);
        }

        if (filter.EscalatedOnly)
        {
            query = query.Where(t => t.Escalated && !Finished.Contains(t.Status));
        }

        if (filter.OverdueOnly)
        {
            query = query.Where(t => !Finished.Contains(t.Status) && ((t.FirstRespondedAt == null && t.FirstResponseDue <= now) || t.ResolveDue <= now));
        }

        if (filter.Search is { } search)
        {
            var digits = search.StartsWith("T-", StringComparison.OrdinalIgnoreCase) ? search[2..] : search;
            if (long.TryParse(digits, out var number))
            {
                query = query.Where(t => t.Number == number);
            }
            else
            {
                var pattern = $"%{search.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal)}%";
                var people = db.Set<User>().Where(u => EF.Functions.ILike(u.DisplayName, pattern) || EF.Functions.ILike(u.Email, pattern)).Select(u => u.Id);
                query = query.Where(t => EF.Functions.ILike(t.Subject, pattern) || people.Contains(t.RequesterUserId));
            }
        }

        var total = await query.LongCountAsync(cancellationToken);
        var items = await query
            .OrderBy(t => Finished.Contains(t.Status))
            .ThenByDescending(t => t.Escalated)
            .ThenBy(t => t.FirstRespondedAt == null ? t.FirstResponseDue : t.ResolveDue)
            .ThenBy(t => t.Number)
            .Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<SupportTicket>(items, page.Page, page.Size, total);
    }

    public async Task<IReadOnlyList<SupportTicket>> UnansweredPastTargetAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Set<SupportTicket>()
            .Where(t => t.FirstRespondedAt == null && !t.Escalated && !Finished.Contains(t.Status) && t.FirstResponseDue <= now)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SupportTicket>> QuietResolvedAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var resolvedBefore = now - SupportTicket.ReopenWindow;
        return await db.Set<SupportTicket>().Where(t => t.Status == TicketStatus.Resolved && t.ResolvedAt <= resolvedBefore).ToListAsync(cancellationToken);
    }
}

internal sealed class EfSupportDirectory(PhronesisDbContext db) : ISupportDirectory
{
    public async Task<IReadOnlyDictionary<Guid, SupportPerson>> PeopleAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        ids.Count == 0
            ? new Dictionary<Guid, SupportPerson>()
            : await db.Set<User>().AsNoTracking().Where(u => ids.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => new SupportPerson(u.Id, u.DisplayName, u.Email), cancellationToken);

    public async Task<IReadOnlyList<SupportPerson>> HoldersAsync(IReadOnlyCollection<string> roleKeys, CancellationToken cancellationToken) =>
        (await (from a in db.Set<RoleAssignment>().AsNoTracking()
                join r in db.Set<Role>().AsNoTracking() on a.RoleId equals r.Id
                join u in db.Set<User>().AsNoTracking() on a.UserId equals u.Id
                where roleKeys.Contains(r.Key) && u.Status == AccountStatus.Active
                select new { u.Id, u.DisplayName, u.Email })
            .Distinct().ToListAsync(cancellationToken))
        .Select(u => new SupportPerson(u.Id, u.DisplayName, u.Email)).ToList();
}

internal sealed class RazorSupportEmails(IEmailRenderer renderer, IEmailSender sender, IOptions<WebOptions> web) : ISupportEmails
{
    public async Task SendAsync(EmailAddress to, string subject, string message, string? quote, string button, string path, CancellationToken cancellationToken) =>
        await sender.SendAsync(await renderer.RenderAsync<SupportNoticeTemplate>(to, subject, new Dictionary<string, object?>
        {
            [nameof(SupportNoticeTemplate.Name)] = to.DisplayName,
            [nameof(SupportNoticeTemplate.Title)] = subject,
            [nameof(SupportNoticeTemplate.Message)] = message,
            [nameof(SupportNoticeTemplate.Quote)] = quote,
            [nameof(SupportNoticeTemplate.Button)] = button,
            [nameof(SupportNoticeTemplate.Link)] = web.Value.BaseUrl + path,
        }), cancellationToken);
}

/// <summary>Runs the help desk's clocks every five minutes: escalations for late first replies and closing quiet requests.</summary>
internal sealed partial class SupportSchedule(IServiceScopeFactory scopes, ILogger<SupportSchedule> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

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
                    var result = await scope.ServiceProvider.GetRequiredService<ICommandHandler<RunSupportTimers, int>>().Handle(new RunSupportTimers(), stoppingToken);
                    if (result is { IsSuccess: true, Value: > 0 })
                    {
                        LogChanged(result.Value);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Support timers escalated or closed {Count} requests")]
    private partial void LogChanged(int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Running support timers failed; trying again next run")]
    private partial void LogFailed(Exception exception);
}
