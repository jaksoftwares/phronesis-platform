using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Phronesis.Application.Abstractions;
using Phronesis.Application.People;
using Phronesis.Domain.Identity;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Email.Templates;
using Phronesis.Infrastructure.Identity;
using Phronesis.Infrastructure.Persistence;
using EmailRecipient = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Infrastructure.People;

internal sealed class EfTeacherRepository(PhronesisDbContext db) : ITeacherRepository
{
    public Task<TeacherProfile?> FindProfileByUserAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Set<TeacherProfile>().SingleOrDefaultAsync(t => t.UserId == userId, cancellationToken);

    public Task<TeacherApplication?> FindLatestApplicationAsync(Guid teacherUserId, CancellationToken cancellationToken) =>
        db.Set<TeacherApplication>()
            .Where(a => a.TeacherUserId == teacherUserId)
            .OrderByDescending(a => a.StartedAt)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<TeacherApplication?> FindApplicationAsync(Guid applicationId, CancellationToken cancellationToken) =>
        db.Set<TeacherApplication>().SingleOrDefaultAsync(a => a.Id == applicationId, cancellationToken);

    public async Task<IReadOnlyList<TeacherDocument>> ListDocumentsAsync(Guid applicationId, CancellationToken cancellationToken) =>
        await db.Set<TeacherDocument>().Where(d => d.ApplicationId == applicationId).ToListAsync(cancellationToken);

    public Task<TeacherDocument?> FindDocumentAsync(Guid documentId, CancellationToken cancellationToken) =>
        db.Set<TeacherDocument>().SingleOrDefaultAsync(d => d.Id == documentId, cancellationToken);

    public void Add(TeacherProfile profile) => db.Add(profile);

    public void Add(TeacherApplication application) => db.Add(application);

    public void Add(TeacherDocument document) => db.Add(document);

    public void Remove(TeacherDocument document) => db.Remove(document);
}

internal sealed class EfTeacherReviewDirectory(PhronesisDbContext db) : ITeacherReviewDirectory
{
    public async Task<PagedResult<TeacherApplicationListItem>> ListAsync(
        ReviewStage stage, Guid viewerId, bool onlyMine, PageRequest page, CancellationToken cancellationToken)
    {
        var statuses = stage switch
        {
            ReviewStage.Waiting => new[] { ApplicationStatus.Submitted },
            ReviewStage.InReview => [ApplicationStatus.UnderReview, ApplicationStatus.InterviewScheduled],
            ReviewStage.ChangesRequested => [ApplicationStatus.ChangesRequested],
            _ => [ApplicationStatus.Approved, ApplicationStatus.Rejected],
        };
        var query = db.Set<TeacherApplication>().AsNoTracking().Where(a => statuses.Contains(a.Status));
        if (onlyMine)
        {
            query = query.Where(a => a.AssignedReviewerId == viewerId);
        }

        var total = await query.LongCountAsync(cancellationToken);

        // Oldest first while someone is waiting on us; most recent first once it is with the applicant or decided.
        query = stage is ReviewStage.Waiting or ReviewStage.InReview
            ? query.OrderBy(a => a.SubmittedAt)
            : query.OrderByDescending(a => a.DecidedAt ?? a.SubmittedAt);
        var rows = await query.Skip(page.Skip).Take(page.Size)
            .Select(a => new
            {
                a.Id,
                a.TeacherUserId,
                a.Status,
                a.SubmittedAt,
                a.Submissions,
                a.AssignedReviewerId,
                County = db.Set<TeacherProfile>().Where(p => p.UserId == a.TeacherUserId).Select(p => p.CountyCode).FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);
        var names = await NamesAsync(
            rows.Select(r => r.TeacherUserId).Concat(rows.Where(r => r.AssignedReviewerId != null).Select(r => r.AssignedReviewerId!.Value)),
            cancellationToken);

        return new PagedResult<TeacherApplicationListItem>(
            rows.Select(r => new TeacherApplicationListItem(
                r.Id,
                names.GetValueOrDefault(r.TeacherUserId)?.Name ?? "Applicant",
                names.GetValueOrDefault(r.TeacherUserId)?.Email ?? string.Empty,
                r.County,
                r.Status,
                r.SubmittedAt,
                r.Submissions,
                r.AssignedReviewerId is { } reviewer ? names.GetValueOrDefault(reviewer)?.Name : null,
                r.AssignedReviewerId == viewerId)).ToList(),
            page.Page,
            page.Size,
            total);
    }

    public async Task<IReadOnlyDictionary<Guid, PersonName>> NamesAsync(IEnumerable<Guid> userIds, CancellationToken cancellationToken)
    {
        var ids = userIds.Distinct().ToList();
        return await db.Set<User>().AsNoTracking().Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => new PersonName(u.DisplayName, u.Email), cancellationToken);
    }
}

internal sealed class RazorTeacherEmails(IEmailRenderer renderer, IEmailSender sender, IOptions<WebOptions> web) : ITeacherEmails
{
    public async Task SendApplicationUpdateAsync(
        EmailRecipient to, string subject, string message, string? note, DateTimeOffset? interviewAt, string? meetLink, CancellationToken cancellationToken) =>
        await sender.SendAsync(await renderer.RenderAsync<TeacherApplicationTemplate>(to, subject, new Dictionary<string, object?>
        {
            [nameof(TeacherApplicationTemplate.Name)] = to.DisplayName,
            [nameof(TeacherApplicationTemplate.Title)] = subject,
            [nameof(TeacherApplicationTemplate.Message)] = message,
            [nameof(TeacherApplicationTemplate.Note)] = note,
            [nameof(TeacherApplicationTemplate.InterviewAt)] = interviewAt is { } at ? PasswordEmails.InNairobi(at) : null,
            [nameof(TeacherApplicationTemplate.MeetLink)] = meetLink,
            [nameof(TeacherApplicationTemplate.Link)] = $"{web.Value.BaseUrl}/teach",
        }), cancellationToken);
}
