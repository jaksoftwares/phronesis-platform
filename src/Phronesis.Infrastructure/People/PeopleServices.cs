using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Phronesis.Application.People;
using Phronesis.Domain.People;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.People;

internal sealed class EfPeopleRepository(PhronesisDbContext db) : IPeopleRepository
{
    public Task<LearnerProfile?> FindLearnerByUserAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Set<LearnerProfile>().SingleOrDefaultAsync(l => l.UserId == userId, cancellationToken);

    public Task<GuardianProfile?> FindGuardianByUserAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Set<GuardianProfile>().SingleOrDefaultAsync(g => g.UserId == userId, cancellationToken);

    public void Add(LearnerProfile profile) => db.Add(profile);

    public void Add(GuardianProfile profile) => db.Add(profile);
}

internal sealed class SequenceAdmissionNumbers(PhronesisDbContext db) : IAdmissionNumbers
{
    public async Task<string> NextAsync(DateTimeOffset at, CancellationToken cancellationToken)
    {
        var next = await db.Database
            .SqlQueryRaw<long>($"SELECT nextval('{Schemas.People}.{PeopleServices.AdmissionSequence}') AS \"Value\"")
            .SingleAsync(cancellationToken);
        var year = at.ToOffset(KenyaTime.Offset).Year % 100;
        return string.Create(CultureInfo.InvariantCulture, $"PH{year:00}-{next:000000}");
    }
}

internal static class PeopleServices
{
    public const string AdmissionSequence = "admission_numbers";
}
