using Microsoft.EntityFrameworkCore;
using Phronesis.Application.People;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;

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
