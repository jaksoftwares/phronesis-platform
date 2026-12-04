using Microsoft.EntityFrameworkCore;
using Phronesis.Application.Academic;
using Phronesis.Application.Content;
using Phronesis.Domain.Academic;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Content;

/// <summary>Names the curriculum items something is classified under (resources, questions), in the order it lists them.</summary>
internal static class ClassificationNames
{
    public static async Task<ResourceClassification> NameAsync(
        PhronesisDbContext db,
        ICurriculumCatalogue catalogue,
        IClassificationLookup lookup,
        IReadOnlyList<int> grades,
        IReadOnlyList<string> subjectCodes,
        IReadOnlyList<Guid> topicIds,
        IReadOnlyList<Guid> objectiveIds,
        IReadOnlyList<string> tags,
        CancellationToken cancellationToken)
    {
        var snapshot = await catalogue.CurrentAsync(cancellationToken);
        var topics = topicIds.Count == 0 ? [] : await lookup.TopicNamesAsync(topicIds, cancellationToken);
        var ids = objectiveIds.ToList();
        var objectives = ids.Count == 0
            ? []
            : await db.Set<LearningOutcome>().AsNoTracking().Where(o => ids.Contains(o.Id))
                .Select(o => new ClassifiedObjective(o.Id, o.SubStrandId, o.Text)).ToListAsync(cancellationToken);
        var topicOrder = topicIds.Select((t, i) => (t, i)).ToDictionary(x => x.t, x => x.i);
        var objectiveOrder = ids.Select((o, i) => (o, i)).ToDictionary(x => x.o, x => x.i);
        return new ResourceClassification(
            grades.ToList(),
            subjectCodes.Select(c => new ClassifiedSubject(c, snapshot.FindSubject(c)?.Name ?? c)).ToList(),
            topics.OrderBy(t => topicOrder[t.Id]).ToList(),
            objectives.OrderBy(o => objectiveOrder[o.Id]).ToList(),
            tags.ToList());
    }
}
