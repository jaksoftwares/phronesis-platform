using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Academic;
using Phronesis.Application.Learning;
using Phronesis.Domain.Academic;
using Phronesis.Domain.Assessments;
using Phronesis.Domain.Content;
using Phronesis.Domain.Identity;
using Phronesis.Domain.Learning;
using Phronesis.Domain.People;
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

internal sealed class EfWorkspaceReader(PhronesisDbContext db, ICurriculumCatalogue catalogue) : IWorkspaceReader, IProgressReader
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

    public async Task<LearnerProgressReport> ReportAsync(LearnerProfile learner, string learnerName, IReadOnlyCollection<string>? subjectCodes, CancellationToken cancellationToken)
    {
        var snapshot = await catalogue.CurrentAsync(cancellationToken);
        var codes = (subjectCodes ?? learner.SubjectCodes).Distinct(StringComparer.Ordinal).ToList();
        var grade = learner.Grade;
        var learnerUser = learner.UserId;
        bool InScope(Live l) => l.SubjectCodes.Any(codes.Contains);

        var live = (await LiveResources().Where(l => l.Grades.Contains(grade)).ToListAsync(cancellationToken)).Where(InScope).ToDictionary(l => l.Id);
        var completedProgress = await db.Set<ResourceProgress>().AsNoTracking()
            .Where(p => p.LearnerUserId == learnerUser && p.CompletedAt != null).Select(p => new { p.ResourceId, CompletedAt = p.CompletedAt!.Value })
            .ToListAsync(cancellationToken);
        var attempts = await db.Set<Attempt>().AsNoTracking()
            .Where(a => a.LearnerUserId == learnerUser && a.Status == AttemptStatus.Completed && a.TotalMarks > 0)
            .Select(a => new { a.Id, a.ResourceId, a.Score, a.TotalMarks, CompletedAt = a.CompletedAt!.Value })
            .ToListAsync(cancellationToken);

        // Only resources the viewer may see a learner's progress on: those in scope that are still live.
        var done = completedProgress.Where(p => live.ContainsKey(p.ResourceId)).ToList();
        var results = attempts.Where(a => live.ContainsKey(a.ResourceId))
            .Select(a => new { a.Id, a.ResourceId, Percent = Math.Round((a.Score ?? 0) * 100 / a.TotalMarks, 1), a.CompletedAt }).ToList();

        var subjects = codes.Select(code =>
        {
            var inSubject = live.Values.Where(l => l.SubjectCodes.Contains(code)).ToList();
            var ids = inSubject.Select(l => l.Id).ToHashSet();
            var subjectResults = results.Where(r => ids.Contains(r.ResourceId)).ToList();
            var bestByTopic = subjectResults
                .SelectMany(r => live[r.ResourceId].TopicIds.Select(t => (Topic: t, r.Percent)))
                .GroupBy(x => x.Topic).Select(g => g.Max(x => x.Percent)).ToList();
            return new SubjectMastery(
                code,
                snapshot.FindSubject(code)?.Name ?? code,
                inSubject.Count,
                done.Count(d => ids.Contains(d.ResourceId)),
                bestByTopic.Count,
                bestByTopic.Count > 0 ? Math.Round(bestByTopic.Average(), 1) : null,
                subjectResults.Count,
                subjectResults.Count > 0 ? Math.Round(subjectResults.Average(r => r.Percent), 1) : null);
        }).ToList();

        var assessments = results.OrderByDescending(r => r.CompletedAt)
            .Select(r => new AssessmentResult(r.Id, r.ResourceId, live[r.ResourceId].Title, live[r.ResourceId].SubjectCodes.Where(codes.Contains).ToList(), r.Percent, r.CompletedAt))
            .ToList();
        var timeline = done.Select(d => new TimelineEntry(d.CompletedAt, TimelineKind.ResourceCompleted, d.ResourceId, live[d.ResourceId].Title, null))
            .Concat(results.Select(r => new TimelineEntry(r.CompletedAt, TimelineKind.AssessmentCompleted, r.ResourceId, live[r.ResourceId].Title, r.Percent)))
            .OrderByDescending(e => e.At).Take(50).ToList();

        return new LearnerProgressReport(learner.Id, learnerName, grade, subjects, assessments, timeline);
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

internal sealed class EfTeacherAssignmentRepository(PhronesisDbContext db) : ITeacherAssignmentRepository
{
    public void Add(TeacherAssignment assignment) => db.Add(assignment);

    public Task<TeacherAssignment?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<TeacherAssignment>().SingleOrDefaultAsync(a => a.Id == id, cancellationToken);

    public async Task<IReadOnlyList<TeacherAssignment>> ActiveAsync(Guid? teacherUserId, Guid? learnerId, CancellationToken cancellationToken)
    {
        var query = db.Set<TeacherAssignment>().Where(a => a.EndedAt == null);
        if (teacherUserId is { } teacher)
        {
            query = query.Where(a => a.TeacherUserId == teacher);
        }

        if (learnerId is { } learner)
        {
            query = query.Where(a => a.LearnerId == learner);
        }

        return await query.OrderBy(a => a.AssignedAt).ToListAsync(cancellationToken);
    }
}

internal sealed class TeacherAssignmentConfiguration : IEntityTypeConfiguration<TeacherAssignment>
{
    public void Configure(EntityTypeBuilder<TeacherAssignment> builder)
    {
        builder.ToTable("teacher_assignments", Schemas.Learning);
        builder.HasKey(a => a.Id);
        builder.Ignore(a => a.IsActive);
        builder.Property(a => a.SubjectCode).HasMaxLength(60);
        builder.HasIndex(a => new { a.TeacherUserId, a.LearnerId, a.SubjectCode }).IsUnique().HasFilter("ended_at IS NULL");
        builder.HasIndex(a => a.LearnerId);
    }
}

/// <summary>Read-only: learners for the Staff Console, and the teachers who could be assigned to them (D-033).</summary>
internal sealed class EfLearnerDirectory(PhronesisDbContext db) : ILearnerDirectory
{
    /// <summary>Set by initialisers, not a constructor, so filters and ordering on it translate to SQL.</summary>
    private sealed class Row
    {
        public Guid Id { get; init; }

        public string Name { get; init; } = string.Empty;

        public string Email { get; init; } = string.Empty;

        public string AdmissionNumber { get; init; } = string.Empty;

        public int Grade { get; init; }

        public List<string> SubjectCodes { get; init; } = [];

        public LearnerStatus Status { get; init; }
    }

    private IQueryable<Row> Rows() =>
        from l in db.Set<LearnerProfile>().AsNoTracking()
        join u in db.Set<User>().AsNoTracking() on l.UserId equals u.Id
        select new Row { Id = l.Id, Name = u.DisplayName, Email = u.Email, AdmissionNumber = l.AdmissionNumber, Grade = l.Grade, SubjectCodes = l.SubjectCodes.ToList(), Status = l.Status };

    public async Task<PagedResult<LearnerListItem>> SearchAsync(string? search, int? grade, PageRequest page, CancellationToken cancellationToken)
    {
        var rows = Rows();
        if (search is not null)
        {
            var pattern = "%" + search.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
            rows = rows.Where(r => EF.Functions.ILike(r.Name, pattern, "\\") || EF.Functions.ILike(r.Email, pattern, "\\") || EF.Functions.ILike(r.AdmissionNumber, pattern, "\\"));
        }

        if (grade is { } g)
        {
            rows = rows.Where(r => r.Grade == g);
        }

        var total = await rows.LongCountAsync(cancellationToken);
        var items = await rows.OrderBy(r => r.Name).ThenBy(r => r.Id).Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<LearnerListItem>(await WithAssignmentsAsync(items, cancellationToken), page.Page, page.Size, total);
    }

    public async Task<LearnerListItem?> FindAsync(Guid learnerId, CancellationToken cancellationToken)
    {
        var row = await Rows().Where(r => r.Id == learnerId).SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : (await WithAssignmentsAsync([row], cancellationToken))[0];
    }

    public async Task<IReadOnlyList<QualifiedTeacher>> QualifiedTeachersAsync(int grade, string subjectCode, CancellationToken cancellationToken)
    {
        // Competences are stored as JSON on the profile, so the subject is matched here; active teachers are few.
        var active = await db.Set<TeacherProfile>().AsNoTracking().Where(t => t.Status == TeacherStatus.Active).ToListAsync(cancellationToken);
        var ids = active.Where(t => t.Competences.Any(c => c.Grade == grade && c.SubjectCode == subjectCode)).Select(t => t.UserId).ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var names = await db.Set<User>().AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);
        var load = await db.Set<TeacherAssignment>().AsNoTracking()
            .Where(a => a.EndedAt == null && ids.Contains(a.TeacherUserId))
            .GroupBy(a => a.TeacherUserId)
            .Select(g => new { Teacher = g.Key, Learners = g.Select(a => a.LearnerId).Distinct().Count() })
            .ToDictionaryAsync(x => x.Teacher, x => x.Learners, cancellationToken);
        return ids.Where(names.ContainsKey)
            .Select(id => new QualifiedTeacher(id, names[id], load.GetValueOrDefault(id)))
            .OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private async Task<IReadOnlyList<LearnerListItem>> WithAssignmentsAsync(IReadOnlyList<Row> rows, CancellationToken cancellationToken)
    {
        var ids = rows.Select(r => r.Id).ToList();
        var counts = await db.Set<TeacherAssignment>().AsNoTracking()
            .Where(a => a.EndedAt == null && ids.Contains(a.LearnerId))
            .GroupBy(a => a.LearnerId)
            .Select(g => new { Learner = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Learner, x => x.Count, cancellationToken);
        return rows.Select(r => new LearnerListItem(r.Id, r.Name, r.Email, r.AdmissionNumber, r.Grade, r.SubjectCodes, r.Status, counts.GetValueOrDefault(r.Id))).ToList();
    }
}

internal sealed class EfAssignedWorkRepository(PhronesisDbContext db) : IAssignedWorkRepository
{
    public void Add(AssignedWork work) => db.Add(work);

    public Task<AssignedWork?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<AssignedWork>().SingleOrDefaultAsync(w => w.Id == id, cancellationToken);
}

/// <summary>Read-only: resources a teacher can set, and work with each learner's state worked out from their activity.</summary>
internal sealed class EfAssignedWorkReader(PhronesisDbContext db, ICurriculumCatalogue catalogue) : IAssignedWorkReader
{
    /// <summary>Set by initialisers so filters translate to SQL.</summary>
    private sealed class Live
    {
        public Guid Id { get; init; }

        public int Number { get; init; }

        public ResourceType Type { get; init; }

        public string Title { get; init; } = string.Empty;

        public AccessLevel Access { get; init; }

        public DateTimeOffset? PublishedAt { get; init; }

        public List<int> Grades { get; init; } = [];

        public List<string> SubjectCodes { get; init; } = [];
    }

    private IQueryable<Live> LiveResources() =>
        from r in db.Set<Resource>().AsNoTracking()
        from v in db.Set<ResourceVersion>().AsNoTracking()
        where r.PublishedVersion != null && r.Status != ResourceStatus.Archived && r.Access != AccessLevel.StaffOnly
              && v.ResourceId == r.Id && v.Number == r.PublishedVersion
        select new Live
        {
            Id = r.Id, Number = r.Number, Type = v.Type ?? r.Type, Title = v.Title ?? r.Title, Access = r.Access, PublishedAt = v.PublishedAt,
            Grades = v.Grades.ToList(), SubjectCodes = v.SubjectCodes.ToList(),
        };

    private static WorkResource View(Live l) => new(l.Id, $"R{l.Number:D6}", l.Type, l.Title, l.Access, l.Grades, l.SubjectCodes);

    public async Task<PagedResult<WorkResource>> ResourcesAsync(int grade, string subjectCode, string? search, PageRequest page, CancellationToken cancellationToken)
    {
        var rows = LiveResources().Where(l => l.Grades.Contains(grade) && l.SubjectCodes.Contains(subjectCode));
        if (search is not null)
        {
            var pattern = "%" + search.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
            rows = rows.Where(l => EF.Functions.ILike(l.Title, pattern, "\\"));
        }

        var total = await rows.LongCountAsync(cancellationToken);
        var items = await rows.OrderByDescending(l => l.PublishedAt).ThenBy(l => l.Id).Skip(page.Skip).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<WorkResource>(items.Select(View).ToList(), page.Page, page.Size, total);
    }

    public async Task<WorkResource?> FindResourceAsync(Guid resourceId, CancellationToken cancellationToken) =>
        await LiveResources().Where(l => l.Id == resourceId).SingleOrDefaultAsync(cancellationToken) is { } live ? View(live) : null;

    public async Task<IReadOnlyList<TeacherWorkItem>> ForTeacherAsync(Guid teacherUserId, CancellationToken cancellationToken)
    {
        var works = await db.Set<AssignedWork>().AsNoTracking()
            .Where(w => w.TeacherUserId == teacherUserId && w.WithdrawnAt == null)
            .OrderByDescending(w => w.SetAt).ToListAsync(cancellationToken);
        if (works.Count == 0)
        {
            return [];
        }

        // A teacher sees how a learner is doing only while still assigned to them in the subject (D-033).
        var assigned = (await db.Set<TeacherAssignment>().AsNoTracking()
                .Where(a => a.TeacherUserId == teacherUserId && a.EndedAt == null)
                .Select(a => new { a.LearnerId, a.SubjectCode }).ToListAsync(cancellationToken))
            .Select(a => (a.LearnerId, a.SubjectCode)).ToHashSet();
        var learnerIds = works.SelectMany(w => w.LearnerIds).Distinct().ToList();
        var learners = await (from l in db.Set<LearnerProfile>().AsNoTracking()
                              join u in db.Set<User>().AsNoTracking() on l.UserId equals u.Id
                              where learnerIds.Contains(l.Id)
                              select new { l.Id, l.UserId, l.Grade, u.DisplayName }).ToDictionaryAsync(l => l.Id, cancellationToken);
        var resources = await Resources(works.Select(w => w.ResourceId), cancellationToken);
        var states = await StatesAsync(learners.Values.Select(l => l.UserId).ToList(), works.Select(w => w.ResourceId).ToList(), cancellationToken);
        var snapshot = await catalogue.CurrentAsync(cancellationToken);

        return works.Where(w => resources.ContainsKey(w.ResourceId)).Select(w =>
        {
            var r = resources[w.ResourceId];
            var rows = w.LearnerIds.Where(id => learners.ContainsKey(id) && assigned.Contains((id, w.SubjectCode)))
                .Select(id =>
                {
                    var l = learners[id];
                    var (state, score) = states.GetValueOrDefault((l.UserId, w.ResourceId));
                    return new WorkLearner(id, l.DisplayName, state, score);
                })
                .OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            var grade = w.LearnerIds.Select(id => learners.GetValueOrDefault(id)?.Grade).FirstOrDefault(g => g is not null) ?? 0;
            return new TeacherWorkItem(w.Id, r.Id, $"R{r.Number:D6}", r.Type, r.Title, w.SubjectCode, snapshot.FindSubject(w.SubjectCode)?.Name ?? w.SubjectCode,
                grade, w.Note, w.DueAt, w.SetAt, rows);
        }).ToList();
    }

    public async Task<IReadOnlyList<LearnerWorkItem>> ForLearnerAsync(Guid learnerId, Guid learnerUserId, CancellationToken cancellationToken)
    {
        var works = await db.Set<AssignedWork>().AsNoTracking()
            .Where(w => w.WithdrawnAt == null && w.LearnerIds.Contains(learnerId))
            .ToListAsync(cancellationToken);
        if (works.Count == 0)
        {
            return [];
        }

        var resources = await Resources(works.Select(w => w.ResourceId), cancellationToken);
        var teacherIds = works.Select(w => w.TeacherUserId).Distinct().ToList();
        var teachers = await db.Set<User>().AsNoTracking().Where(u => teacherIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancellationToken);
        var states = await StatesAsync([learnerUserId], works.Select(w => w.ResourceId).ToList(), cancellationToken);
        var snapshot = await catalogue.CurrentAsync(cancellationToken);

        return works.Where(w => resources.ContainsKey(w.ResourceId))
            .OrderBy(w => w.DueAt is null).ThenBy(w => w.DueAt).ThenByDescending(w => w.SetAt)
            .Select(w =>
            {
                var r = resources[w.ResourceId];
                var (state, score) = states.GetValueOrDefault((learnerUserId, w.ResourceId));
                return new LearnerWorkItem(w.Id, r.Id, $"R{r.Number:D6}", r.Type, r.Title, w.SubjectCode, snapshot.FindSubject(w.SubjectCode)?.Name ?? w.SubjectCode,
                    teachers.GetValueOrDefault(w.TeacherUserId) ?? string.Empty, w.Note, w.DueAt, w.SetAt, state, score);
            }).ToList();
    }

    private async Task<Dictionary<Guid, Live>> Resources(IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        var list = ids.Distinct().ToList();
        return await LiveResources().Where(l => list.Contains(l.Id)).ToDictionaryAsync(l => l.Id, cancellationToken);
    }

    /// <summary>Each learner's state on each resource: done once finished, started once opened; with their best marked score.</summary>
    private async Task<Dictionary<(Guid User, Guid Resource), (WorkState State, decimal? Score)>> StatesAsync(
        IReadOnlyList<Guid> learnerUserIds, IReadOnlyList<Guid> resourceIds, CancellationToken cancellationToken)
    {
        var progress = await db.Set<ResourceProgress>().AsNoTracking()
            .Where(p => learnerUserIds.Contains(p.LearnerUserId) && resourceIds.Contains(p.ResourceId))
            .Select(p => new { p.LearnerUserId, p.ResourceId, p.CompletedAt }).ToListAsync(cancellationToken);
        var attempts = await db.Set<Attempt>().AsNoTracking()
            .Where(a => learnerUserIds.Contains(a.LearnerUserId) && resourceIds.Contains(a.ResourceId))
            .Select(a => new { a.LearnerUserId, a.ResourceId, a.Status, a.Score, a.TotalMarks }).ToListAsync(cancellationToken);

        var states = new Dictionary<(Guid, Guid), (WorkState, decimal?)>();
        foreach (var p in progress)
        {
            states[(p.LearnerUserId, p.ResourceId)] = (p.CompletedAt is null ? WorkState.Started : WorkState.Done, null);
        }

        foreach (var group in attempts.GroupBy(a => (a.LearnerUserId, a.ResourceId)))
        {
            var marked = group.Where(a => a.Status == AttemptStatus.Completed && a.TotalMarks > 0).ToList();
            decimal? best = marked.Count > 0 ? marked.Max(a => Math.Round((a.Score ?? 0) * 100 / a.TotalMarks, 1)) : null;
            var state = marked.Count > 0 ? WorkState.Done : states.GetValueOrDefault(group.Key).Item1 is WorkState.Done ? WorkState.Done : WorkState.Started;
            states[group.Key] = (state, best);
        }

        return states;
    }
}

internal sealed class AssignedWorkConfiguration : IEntityTypeConfiguration<AssignedWork>
{
    public void Configure(EntityTypeBuilder<AssignedWork> builder)
    {
        builder.ToTable("assigned_work", Schemas.Learning);
        builder.HasKey(w => w.Id);
        builder.Ignore(w => w.IsWithdrawn);
        builder.Property(w => w.SubjectCode).HasMaxLength(60);
        builder.Property(w => w.Note).HasMaxLength(AssignedWork.MaxNoteLength);
        builder.PrimitiveCollection(w => w.LearnerIds).HasField("_learnerIds").UsePropertyAccessMode(PropertyAccessMode.Field).HasColumnName("learner_ids");
        builder.HasIndex(w => w.TeacherUserId);
        builder.HasIndex(w => w.LearnerIds).HasMethod("gin");
    }
}
