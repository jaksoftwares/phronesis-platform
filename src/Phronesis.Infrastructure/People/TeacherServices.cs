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

    public void Add(TeacherProfile profile) => db.Add(profile);

    public void Add(TeacherApplication application) => db.Add(application);
}
