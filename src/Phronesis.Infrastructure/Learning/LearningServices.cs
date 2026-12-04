using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Academic;
using Phronesis.Application.Learning;
using Phronesis.Domain.Academic;
using Phronesis.Domain.Assessments;
using Phronesis.Domain.Content;
using Phronesis.Domain.Learning;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Learning;

internal sealed class EfLearningRepository(PhronesisDbContext db) : ILearningRepository
{
    public Task<ResourceProgress?> FindProgressAsync(Guid learnerUserId, Guid resourceId, CancellationToken cancellationToken) =>
        db.Set<ResourceProgress>().SingleOrDefaultAsync(p => p.LearnerUserId == learnerUserId && p.ResourceId == resourceId, cancellationToken);

    public void Add(ResourceProgress progress) => db.Add(progress);

    public Task<Bookmark?> FindBookmarkAsync(Guid learnerUserId, Guid resourceId, CancellationToken cancellationToken) =>
        db.Set<Bookmark>().SingleOrDefaultAsync(b => b.LearnerUserId == learnerUserId && b.ResourceId == resourceId, cancellationToken);

    public void Add(Bookmark bookmark) => db.Add(bookmark);

    public void Remove(Bookmark bookmark) => db.Remove(bookmark);
}

internal sealed class EfWorkspaceReader(PhronesisDbContext db, ICurriculumCatalogue catalogue) : IWorkspaceReader
{
    private const int ContinueCount = 5;
    private const int RecentCount = 8;

    /// <summary>A resource as learners see it: the live version's copy. Withdrawn and staff-only resources are left out.</summary>
    private sealed class Live
    {
        public Guid Id { get; init; }

        public int Number { get; init; }

        public ResourceType Type { get; init; }

        public string Title { get; init; } = string.Empty;

        public List<int> Grades { get; init; } = [];

        public List<string> SubjectCodes { get; init; } = [];

        public List<Guid> TopicIds { get; init; } = [];
    }

    private IQueryable<Live> LiveResources() =>
        from r in db.Set<Resource>().AsNoTracking()
        from v in db.Set<ResourceVersion>().AsNoTracking()
        where r.PublishedVersion != null && r.Status != ResourceStatus.Archived && r.Access != AccessLevel.StaffOnly
              && v.ResourceId == r.Id && v.Number == r.PublishedVersion
        select new Live
        {
            Id = r.Id, Number = r.Number, Type = v.Type ?? r.Type, Title = v.Title ?? r.Title,
            Grades = v.Grades.ToList(), SubjectCodes = v.SubjectCodes.ToList(), TopicIds = v.TopicIds.ToList(),
        };

    public async Task<WorkspaceDashboard> DashboardAsync(Guid learnerUserId, int? grade, IReadOnlyList<string> subjectCodes, CancellationToken cancellationToken)
    {
        var progress = await db.Set<ResourceProgress>().AsNoTracking().Where(p => p.LearnerUserId == learnerUserId)
            .OrderByDescending(p => p.LastOpenedAt).Take(50).ToListAsync(cancellationToken);
        var bookmarks = await db.Set<Bookmark>().AsNoTracking().Where(b => b.LearnerUserId == learnerUserId).Select(b => b.ResourceId).ToListAsync(cancellationToken);
        var visible = await Titles(progress.Select(p => p.ResourceId), cancellationToken);
        var rows = progress.Where(p => visible.ContainsKey(p.ResourceId)).Select(p => View(visible[p.ResourceId], p, bookmarks.Contains(p.ResourceId))).ToList();

        var attempts = await (from a in db.Set<Attempt>().AsNoTracking()
                              join r in db.Set<Resource>().AsNoTracking() on a.ResourceId equals r.Id
                              where a.LearnerUserId == learnerUserId
                              orderby a.StartedAt descending
                              select new { a.Id, a.ResourceId, r.Title, a.Status, a.Score, a.TotalMarks, a.StartedAt })
            .Take(RecentCount).ToListAsync(cancellationToken);

        var subjects = new List<SubjectSummary>();
        if (grade is { } g && subjectCodes.Count > 0)
        {
            var snapshot = await catalogue.CurrentAsync(cancellationToken);
            var codes = subjectCodes.ToList();
            var available = (await LiveResources().Where(l => l.Grades.Contains(g)).ToListAsync(cancellationToken))
                .Where(l => l.SubjectCodes.Any(codes.Contains)).ToList();
            var ids = available.Select(a => a.Id).ToList();
            var completed = await db.Set<ResourceProgress>().AsNoTracking()
                .Where(p => p.LearnerUserId == learnerUserId && p.CompletedAt != null && ids.Contains(p.ResourceId)).Select(p => p.ResourceId).ToListAsync(cancellationToken);
            subjects.AddRange(codes.Select(code =>
            {
                var inSubject = available.Where(a => a.SubjectCodes.Contains(code)).Select(a => a.Id).ToList();
                return new SubjectSummary(code, snapshot.FindSubject(code)?.Name ?? code, inSubject.Count, inSubject.Count(completed.Contains));
            }));
        }

        return new WorkspaceDashboard(
            rows.Where(r => r.CompletedAt is null).Take(ContinueCount).ToList(),
            rows.Take(RecentCount).ToList(),
            attempts.Select(a => new RecentAttempt(a.Id, a.ResourceId, a.Title, a.Status, a.Status == AttemptStatus.Completed ? a.Score : null, a.TotalMarks, a.StartedAt)).ToList(),
            subjects,
            bookmarks.Count);
    }

    public async Task<PagedResult<WorkspaceResource>> HistoryAsync(Guid learnerUserId, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<ResourceProgress>().AsNoTracking().Where(p => p.LearnerUserId == learnerUserId);
        var total = await query.LongCountAsync(cancellationToken);
        var progress = await query.OrderByDescending(p => p.LastOpenedAt).Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        var bookmarks = await db.Set<Bookmark>().AsNoTracking().Where(b => b.LearnerUserId == learnerUserId).Select(b => b.ResourceId).ToListAsync(cancellationToken);
        var visible = await Titles(progress.Select(p => p.ResourceId), cancellationToken);
        var items = progress.Where(p => visible.ContainsKey(p.ResourceId)).Select(p => View(visible[p.ResourceId], p, bookmarks.Contains(p.ResourceId))).ToList();
        return new PagedResult<WorkspaceResource>(items, page.Page, page.Size, total);
    }

    public async Task<PagedResult<WorkspaceResource>> BookmarksAsync(Guid learnerUserId, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<Bookmark>().AsNoTracking().Where(b => b.LearnerUserId == learnerUserId);
        var total = await query.LongCountAsync(cancellationToken);
        var saved = await query.OrderByDescending(b => b.SavedAt).Skip(page.Skip).Take(page.Size).Select(b => b.ResourceId).ToListAsync(cancellationToken);
        var progress = await db.Set<ResourceProgress>().AsNoTracking().Where(p => p.LearnerUserId == learnerUserId && saved.Contains(p.ResourceId))
            .ToDictionaryAsync(p => p.ResourceId, cancellationToken);
        var visible = await Titles(saved, cancellationToken);
        var items = saved.Where(visible.ContainsKey).Select(id => View(visible[id], progress.GetValueOrDefault(id), true)).ToList();
        return new PagedResult<WorkspaceResource>(items, page.Page, page.Size, total);
    }

    public async Task<SubjectProgress?> SubjectProgressAsync(Guid learnerUserId, int grade, string subjectCode, CancellationToken cancellationToken)
    {
        var snapshot = await catalogue.CurrentAsync(cancellationToken);
        if (!snapshot.IsOffered(grade, subjectCode))
        {
            return null;
        }

        var topics = await (from sub in db.Set<SubStrand>().AsNoTracking()
                            join strand in db.Set<Strand>().AsNoTracking() on sub.StrandId equals strand.Id
                            join offering in db.Set<GradeSubject>().AsNoTracking() on strand.OfferingId equals offering.Id
                            join g in db.Set<Grade>().AsNoTracking() on offering.GradeId equals g.Id
                            join s in db.Set<Subject>().AsNoTracking() on offering.SubjectId equals s.Id
                            where g.Number == grade && s.Code == subjectCode && !sub.IsArchived && !strand.IsArchived
                            orderby strand.SortOrder, sub.SortOrder
                            select new { sub.Id, sub.Number, sub.Name })
            .ToListAsync(cancellationToken);
        var live = (await LiveResources().Where(l => l.Grades.Contains(grade) && l.SubjectCodes.Contains(subjectCode)).ToListAsync(cancellationToken)).ToList();
        var ids = live.Select(l => l.Id).ToList();
        var completed = await db.Set<ResourceProgress>().AsNoTracking()
            .Where(p => p.LearnerUserId == learnerUserId && p.CompletedAt != null && ids.Contains(p.ResourceId)).Select(p => p.ResourceId).ToListAsync(cancellationToken);
        var attempts = await db.Set<Attempt>().AsNoTracking()
            .Where(a => a.LearnerUserId == learnerUserId && a.Status == AttemptStatus.Completed && ids.Contains(a.ResourceId) && a.TotalMarks > 0)
            .Select(a => new { a.ResourceId, a.Score, a.TotalMarks }).ToListAsync(cancellationToken);

        var views = topics.Select(t =>
        {
            var inTopic = live.Where(l => l.TopicIds.Contains(t.Id)).Select(l => l.Id).ToList();
            var scores = attempts.Where(a => inTopic.Contains(a.ResourceId)).Select(a => Math.Round((a.Score ?? 0) * 100 / a.TotalMarks, 1)).ToList();
            return new TopicProgress(t.Id, t.Number, t.Name, inTopic.Count, inTopic.Count(completed.Contains), scores.Count > 0 ? scores.Max() : null);
        }).ToList();
        return new SubjectProgress(grade, subjectCode, snapshot.FindSubject(subjectCode)?.Name ?? subjectCode, views);
    }

    private async Task<Dictionary<Guid, Live>> Titles(IEnumerable<Guid> resourceIds, CancellationToken cancellationToken)
    {
        var ids = resourceIds.Distinct().ToList();
        return ids.Count == 0 ? [] : await LiveResources().Where(l => ids.Contains(l.Id)).ToDictionaryAsync(l => l.Id, cancellationToken);
    }

    private static WorkspaceResource View(Live resource, ResourceProgress? progress, bool bookmarked) =>
        new(resource.Id, $"R{resource.Number:D6}", resource.Type, resource.Title, progress?.LastOpenedAt, progress?.SecondsSpent ?? 0, progress?.CompletedAt, bookmarked);
}

internal sealed class ResourceProgressConfiguration : IEntityTypeConfiguration<ResourceProgress>
{
    public void Configure(EntityTypeBuilder<ResourceProgress> builder)
    {
        builder.ToTable("resource_progress", Schemas.Learning);
        builder.HasKey(p => p.Id);
        builder.HasIndex(p => new { p.LearnerUserId, p.ResourceId }).IsUnique();
        builder.HasIndex(p => new { p.LearnerUserId, p.LastOpenedAt });
    }
}

internal sealed class BookmarkConfiguration : IEntityTypeConfiguration<Bookmark>
{
    public void Configure(EntityTypeBuilder<Bookmark> builder)
    {
        builder.ToTable("bookmarks", Schemas.Learning);
        builder.HasKey(b => b.Id);
        builder.HasIndex(b => new { b.LearnerUserId, b.ResourceId }).IsUnique();
        builder.HasIndex(b => new { b.LearnerUserId, b.SavedAt });
    }
}
