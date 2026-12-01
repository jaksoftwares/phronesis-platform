using Phronesis.Application.Abstractions;
using Phronesis.Domain.Academic;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Academic;

/// <summary>Shared steps: refresh caches, record the audit entry, and answer with the updated view.</summary>
internal sealed class CurriculumEditing(
    ICurriculumRepository repository, ICurriculumReader reader, ICurriculumCatalogue catalogue, IAuditTrail audit, IUnitOfWork unitOfWork)
{
    public ICurriculumRepository Repository => repository;

    public void Record(string action, string targetType, string targetId, object? before, object? after)
    {
        // Invalidated now and again after commit (CurriculumChanged), so a reload racing the transaction can't stick.
        catalogue.Invalidate();
        audit.Record(action, targetType, targetId, before, after);
    }

    public async Task<CurriculumOverview> OverviewAsync(CancellationToken cancellationToken)
    {
        await unitOfWork.FlushAsync(cancellationToken);
        return await reader.OverviewAsync(cancellationToken);
    }

    /// <summary>The editing outline of the offering an item belongs to, including this command's changes.</summary>
    public async Task<Result<SubjectOutline>> OutlineAsync(Guid offeringId, CancellationToken cancellationToken)
    {
        await unitOfWork.FlushAsync(cancellationToken);
        var offering = await repository.FindOfferingByIdAsync(offeringId, cancellationToken);
        var grade = (await repository.GradesAsync(cancellationToken)).FirstOrDefault(g => g.Id == offering?.GradeId);
        var subject = offering is null ? null : await repository.FindSubjectByIdAsync(offering.SubjectId, cancellationToken);
        if (grade is null || subject is null)
        {
            return CurriculumErrors.NotFound;
        }

        return await reader.OutlineAsync(grade.Number, subject.Code, includeArchived: true, cancellationToken) is { } outline
            ? outline
            : CurriculumErrors.NotFound;
    }

    /// <summary>The next position at the end of a list.</summary>
    public static int Next(IEnumerable<int> orders) => orders.DefaultIfEmpty(0).Max() + 1;
}

// ---------------------------------------------------------------- levels, grades, subjects, offerings

[Audited("curriculum.level_create")]
public sealed record CreateLevel(string Code, string Name) : ICommand<CurriculumOverview>;

internal sealed class CreateLevelHandler(CurriculumEditing editing) : ICommandHandler<CreateLevel, CurriculumOverview>
{
    public async Task<Result<CurriculumOverview>> Handle(CreateLevel command, CancellationToken ct)
    {
        var repo = editing.Repository;
        var curriculum = await repo.FindCurriculumAsync(ct);
        if (curriculum is null)
        {
            return CurriculumErrors.NotFound;
        }

        if (await repo.FindLevelAsync(command.Code ?? string.Empty, ct) is not null)
        {
            return CurriculumErrors.Taken("That code");
        }

        var created = EducationLevel.Create(curriculum.Id, command.Code ?? string.Empty, command.Name, CurriculumEditing.Next((await repo.LevelsAsync(ct)).Select(l => l.SortOrder)));
        if (created.IsFailure)
        {
            return created.Error;
        }

        repo.Add(created.Value);
        editing.Record("curriculum.level_create", "EducationLevel", created.Value.Code, null, new { created.Value.Code, created.Value.Name });
        return await editing.OverviewAsync(ct);
    }
}

[Audited("curriculum.grade_create")]
public sealed record CreateGrade(int Number, string Name, string LevelCode) : ICommand<CurriculumOverview>;

internal sealed class CreateGradeHandler(CurriculumEditing editing) : ICommandHandler<CreateGrade, CurriculumOverview>
{
    public async Task<Result<CurriculumOverview>> Handle(CreateGrade command, CancellationToken ct)
    {
        var repo = editing.Repository;
        var curriculum = await repo.FindCurriculumAsync(ct);
        var level = await repo.FindLevelAsync(command.LevelCode ?? string.Empty, ct);
        if (curriculum is null || level is null)
        {
            return CurriculumErrors.NotFound;
        }

        if (await repo.FindGradeAsync(command.Number, ct) is not null)
        {
            return CurriculumErrors.Taken("That grade number");
        }

        var created = Grade.Create(curriculum.Id, level.Id, command.Number, command.Name, command.Number);
        if (created.IsFailure)
        {
            return created.Error;
        }

        repo.Add(created.Value);
        editing.Record("curriculum.grade_create", "Grade", command.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), null,
            new { command.Number, created.Value.Name, Level = level.Code });
        return await editing.OverviewAsync(ct);
    }
}

[Audited("curriculum.subject_create")]
public sealed record CreateSubject(string Code, string Name) : ICommand<CurriculumOverview>;

internal sealed class CreateSubjectHandler(CurriculumEditing editing) : ICommandHandler<CreateSubject, CurriculumOverview>
{
    public async Task<Result<CurriculumOverview>> Handle(CreateSubject command, CancellationToken ct)
    {
        var repo = editing.Repository;
        var curriculum = await repo.FindCurriculumAsync(ct);
        if (curriculum is null)
        {
            return CurriculumErrors.NotFound;
        }

        if (await repo.FindSubjectAsync(command.Code ?? string.Empty, ct) is not null)
        {
            return CurriculumErrors.Taken("That code");
        }

        var created = Subject.Create(curriculum.Id, command.Code ?? string.Empty, command.Name, CurriculumEditing.Next((await repo.SubjectsAsync(ct)).Select(s => s.SortOrder)));
        if (created.IsFailure)
        {
            return created.Error;
        }

        repo.Add(created.Value);
        editing.Record("curriculum.subject_create", "Subject", created.Value.Code, null, new { created.Value.Code, created.Value.Name });
        return await editing.OverviewAsync(ct);
    }
}

/// <summary>Which kind of top-level item an update names.</summary>
public enum CurriculumItemKind
{
    Level,
    Grade,
    Subject,
}

/// <param name="Key">The level or subject code, or the grade number.</param>
/// <param name="Name">A new name, or null to keep it.</param>
/// <param name="Archived">True to archive, false to restore, null to leave as it is.</param>
[Audited("curriculum.item_update")]
public sealed record UpdateCurriculumItem(CurriculumItemKind Kind, string Key, string? Name, bool? Archived) : ICommand<CurriculumOverview>;

internal sealed class UpdateCurriculumItemHandler(CurriculumEditing editing) : ICommandHandler<UpdateCurriculumItem, CurriculumOverview>
{
    public async Task<Result<CurriculumOverview>> Handle(UpdateCurriculumItem command, CancellationToken ct)
    {
        var repo = editing.Repository;
        CurriculumItem? item = command.Kind switch
        {
            CurriculumItemKind.Level => await repo.FindLevelAsync(command.Key, ct),
            CurriculumItemKind.Grade => int.TryParse(command.Key, out var n) ? await repo.FindGradeAsync(n, ct) : null,
            _ => await repo.FindSubjectAsync(command.Key, ct),
        };
        if (item is null)
        {
            return CurriculumErrors.NotFound;
        }

        var before = new { item.Name, item.IsArchived };
        if (command.Name is not null && item.Rename(command.Name) is { IsFailure: true } renamed)
        {
            return renamed.Error;
        }

        if (command.Archived == true)
        {
            item.Archive();
        }
        else if (command.Archived == false)
        {
            item.Restore();
        }

        editing.Record("curriculum.item_update", command.Kind.ToString(), command.Key, before, new { item.Name, item.IsArchived });
        return await editing.OverviewAsync(ct);
    }
}

/// <summary>A grade offers a subject (creating the offering the first time), or stops offering it (archived, kept).</summary>
[Audited("curriculum.offering_set")]
public sealed record SetOffering(int Grade, string SubjectCode, bool Offered) : ICommand<CurriculumOverview>;

internal sealed class SetOfferingHandler(CurriculumEditing editing) : ICommandHandler<SetOffering, CurriculumOverview>
{
    public async Task<Result<CurriculumOverview>> Handle(SetOffering command, CancellationToken ct)
    {
        var repo = editing.Repository;
        var grade = await repo.FindGradeAsync(command.Grade, ct);
        var subject = await repo.FindSubjectAsync(command.SubjectCode, ct);
        if (grade is null || subject is null)
        {
            return CurriculumErrors.NotFound;
        }

        var offering = await repo.FindOfferingAsync(grade.Id, subject.Id, ct);
        if (offering is null && command.Offered)
        {
            repo.Add(GradeSubject.Offer(grade.Id, subject.Id));
        }
        else if (offering is not null && command.Offered)
        {
            offering.Restore();
        }
        else
        {
            offering?.Archive();
        }

        editing.Record("curriculum.offering_set", "GradeSubject", $"{command.Grade}:{command.SubjectCode}", null, new { command.Offered });
        return await editing.OverviewAsync(ct);
    }
}

// ---------------------------------------------------------------- strands, sub-strands, outcomes

[Audited("curriculum.strand_create")]
public sealed record CreateStrand(int Grade, string SubjectCode, string Number, string Name) : ICommand<SubjectOutline>;

internal sealed class CreateStrandHandler(CurriculumEditing editing) : ICommandHandler<CreateStrand, SubjectOutline>
{
    public async Task<Result<SubjectOutline>> Handle(CreateStrand command, CancellationToken ct)
    {
        var repo = editing.Repository;
        var grade = await repo.FindGradeAsync(command.Grade, ct);
        var subject = await repo.FindSubjectAsync(command.SubjectCode, ct);
        var offering = grade is null || subject is null ? null : await repo.FindOfferingAsync(grade.Id, subject.Id, ct);
        if (offering is null)
        {
            return CurriculumErrors.NotOffered;
        }

        var siblings = await repo.StrandsAsync(offering.Id, ct);
        if (siblings.Any(s => s.Number == command.Number?.Trim()))
        {
            return CurriculumErrors.Taken($"Strand {command.Number?.Trim()}");
        }

        var created = Strand.Create(offering.Id, command.Number ?? string.Empty, command.Name, CurriculumEditing.Next(siblings.Select(s => s.SortOrder)));
        if (created.IsFailure)
        {
            return created.Error;
        }

        repo.Add(created.Value);
        editing.Record("curriculum.strand_create", "Strand", created.Value.Id.ToString(), null,
            new { command.Grade, command.SubjectCode, created.Value.Number, created.Value.Name });
        return await editing.OutlineAsync(offering.Id, ct);
    }
}

[Audited("curriculum.strand_update")]
public sealed record UpdateStrand(Guid Id, string? Number, string? Name, bool? Archived) : ICommand<SubjectOutline>;

internal sealed class UpdateStrandHandler(CurriculumEditing editing) : ICommandHandler<UpdateStrand, SubjectOutline>
{
    public async Task<Result<SubjectOutline>> Handle(UpdateStrand command, CancellationToken ct)
    {
        var repo = editing.Repository;
        var strand = await repo.FindStrandAsync(command.Id, ct);
        if (strand is null)
        {
            return CurriculumErrors.NotFound;
        }

        var before = new { strand.Number, strand.Name, strand.IsArchived };
        if (command.Number is not null && command.Number.Trim() != strand.Number)
        {
            if ((await repo.StrandsAsync(strand.OfferingId, ct)).Any(s => s.Id != strand.Id && s.Number == command.Number.Trim()))
            {
                return CurriculumErrors.Taken($"Strand {command.Number.Trim()}");
            }

            if (strand.Renumber(command.Number) is { IsFailure: true } r)
            {
                return r.Error;
            }
        }

        if (command.Name is not null && strand.Rename(command.Name) is { IsFailure: true } n)
        {
            return n.Error;
        }

        Archive(strand, command.Archived);
        editing.Record("curriculum.strand_update", "Strand", strand.Id.ToString(), before, new { strand.Number, strand.Name, strand.IsArchived });
        return await editing.OutlineAsync(strand.OfferingId, ct);
    }

    internal static void Archive(CurriculumItem item, bool? archived)
    {
        if (archived == true)
        {
            item.Archive();
        }
        else if (archived == false)
        {
            item.Restore();
        }
    }
}

[Audited("curriculum.sub_strand_create")]
public sealed record CreateSubStrand(Guid StrandId, string Number, string Name, int? Lessons) : ICommand<SubjectOutline>;

internal sealed class CreateSubStrandHandler(CurriculumEditing editing) : ICommandHandler<CreateSubStrand, SubjectOutline>
{
    public async Task<Result<SubjectOutline>> Handle(CreateSubStrand command, CancellationToken ct)
    {
        var repo = editing.Repository;
        var strand = await repo.FindStrandAsync(command.StrandId, ct);
        if (strand is null)
        {
            return CurriculumErrors.NotFound;
        }

        var siblings = await repo.SubStrandsAsync(strand.Id, ct);
        if (siblings.Any(s => s.Number == command.Number?.Trim()))
        {
            return CurriculumErrors.Taken($"Sub-strand {command.Number?.Trim()}");
        }

        var created = SubStrand.Create(strand.Id, command.Number ?? string.Empty, command.Name, command.Lessons, CurriculumEditing.Next(siblings.Select(s => s.SortOrder)));
        if (created.IsFailure)
        {
            return created.Error;
        }

        repo.Add(created.Value);
        editing.Record("curriculum.sub_strand_create", "SubStrand", created.Value.Id.ToString(), null,
            new { Strand = strand.Number, created.Value.Number, created.Value.Name, created.Value.Lessons });
        return await editing.OutlineAsync(strand.OfferingId, ct);
    }
}

/// <param name="Lessons">With <paramref name="SetLessons"/>: the new suggested lessons (null clears them).</param>
/// <param name="Prerequisites">Replaces the prerequisites when given.</param>
[Audited("curriculum.sub_strand_update")]
public sealed record UpdateSubStrand(
    Guid Id, string? Number, string? Name, bool SetLessons, int? Lessons, bool? Archived, IReadOnlyList<Guid>? Prerequisites) : ICommand<SubjectOutline>;

internal sealed class UpdateSubStrandHandler(CurriculumEditing editing) : ICommandHandler<UpdateSubStrand, SubjectOutline>
{
    public async Task<Result<SubjectOutline>> Handle(UpdateSubStrand command, CancellationToken ct)
    {
        var repo = editing.Repository;
        var sub = await repo.FindSubStrandAsync(command.Id, ct);
        var strand = sub is null ? null : await repo.FindStrandAsync(sub.StrandId, ct);
        if (sub is null || strand is null)
        {
            return CurriculumErrors.NotFound;
        }

        var before = new { sub.Number, sub.Name, sub.Lessons, sub.IsArchived, Prerequisites = sub.Prerequisites.ToList() };
        if (command.Number is not null && command.Number.Trim() != sub.Number)
        {
            if ((await repo.SubStrandsAsync(strand.Id, ct)).Any(s => s.Id != sub.Id && s.Number == command.Number.Trim()))
            {
                return CurriculumErrors.Taken($"Sub-strand {command.Number.Trim()}");
            }

            if (sub.Renumber(command.Number) is { IsFailure: true } r)
            {
                return r.Error;
            }
        }

        if (command.Name is not null && sub.Rename(command.Name) is { IsFailure: true } n)
        {
            return n.Error;
        }

        if (command.SetLessons && sub.SetLessons(command.Lessons) is { IsFailure: true } l)
        {
            return l.Error;
        }

        if (command.Prerequisites is not null)
        {
            var checkedPrereqs = await CheckPrerequisitesAsync(repo, sub, strand, command.Prerequisites, ct);
            if (checkedPrereqs is not null)
            {
                return checkedPrereqs;
            }

            if (sub.SetPrerequisites(command.Prerequisites) is { IsFailure: true } p)
            {
                return p.Error;
            }
        }

        UpdateStrandHandler.Archive(sub, command.Archived);
        editing.Record("curriculum.sub_strand_update", "SubStrand", sub.Id.ToString(), before,
            new { sub.Number, sub.Name, sub.Lessons, sub.IsArchived, Prerequisites = sub.Prerequisites.ToList() });
        return await editing.OutlineAsync(strand.OfferingId, ct);
    }

    /// <summary>Same subject, not itself, and no chain of prerequisites that leads back to it.</summary>
    private static async Task<Error?> CheckPrerequisitesAsync(
        ICurriculumRepository repo, SubStrand sub, Strand strand, IReadOnlyList<Guid> wanted, CancellationToken ct)
    {
        var offering = await repo.FindOfferingByIdAsync(strand.OfferingId, ct);
        if (offering is null)
        {
            return CurriculumErrors.NotFound;
        }

        var inSubject = (await repo.SubStrandsOfSubjectAsync(offering.SubjectId, ct)).ToDictionary(s => s.Id);
        if (wanted.Any(id => id == sub.Id || !inSubject.ContainsKey(id)))
        {
            return CurriculumErrors.PrerequisitesInvalid;
        }

        // Walk the prerequisites of the wanted ones; reaching this sub-strand would make a circle.
        var seen = new HashSet<Guid>();
        var stack = new Stack<Guid>(wanted);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (id == sub.Id)
            {
                return CurriculumErrors.PrerequisitesInvalid;
            }

            if (seen.Add(id) && inSubject.TryGetValue(id, out var node))
            {
                foreach (var next in node.Prerequisites)
                {
                    stack.Push(next);
                }
            }
        }

        return null;
    }
}

[Audited("curriculum.outcome_create")]
public sealed record CreateOutcome(Guid SubStrandId, string Text) : ICommand<SubjectOutline>;

internal sealed class CreateOutcomeHandler(CurriculumEditing editing) : ICommandHandler<CreateOutcome, SubjectOutline>
{
    public async Task<Result<SubjectOutline>> Handle(CreateOutcome command, CancellationToken ct)
    {
        var repo = editing.Repository;
        var sub = await repo.FindSubStrandAsync(command.SubStrandId, ct);
        var strand = sub is null ? null : await repo.FindStrandAsync(sub.StrandId, ct);
        if (sub is null || strand is null)
        {
            return CurriculumErrors.NotFound;
        }

        var created = LearningOutcome.Create(sub.Id, command.Text, CurriculumEditing.Next((await repo.OutcomesAsync(sub.Id, ct)).Select(o => o.SortOrder)));
        if (created.IsFailure)
        {
            return created.Error;
        }

        repo.Add(created.Value);
        editing.Record("curriculum.outcome_create", "LearningOutcome", created.Value.Id.ToString(), null, new { SubStrand = sub.Number, created.Value.Text });
        return await editing.OutlineAsync(strand.OfferingId, ct);
    }
}

[Audited("curriculum.outcome_update")]
public sealed record UpdateOutcome(Guid Id, string? Text, bool? Archived) : ICommand<SubjectOutline>;

internal sealed class UpdateOutcomeHandler(CurriculumEditing editing) : ICommandHandler<UpdateOutcome, SubjectOutline>
{
    public async Task<Result<SubjectOutline>> Handle(UpdateOutcome command, CancellationToken ct)
    {
        var repo = editing.Repository;
        var outcome = await repo.FindOutcomeAsync(command.Id, ct);
        var sub = outcome is null ? null : await repo.FindSubStrandAsync(outcome.SubStrandId, ct);
        var strand = sub is null ? null : await repo.FindStrandAsync(sub.StrandId, ct);
        if (outcome is null || strand is null)
        {
            return CurriculumErrors.NotFound;
        }

        var before = new { outcome.Text, outcome.IsArchived };
        if (command.Text is not null && outcome.Reword(command.Text) is { IsFailure: true } t)
        {
            return t.Error;
        }

        if (command.Archived == true)
        {
            outcome.Archive();
        }
        else if (command.Archived == false)
        {
            outcome.Restore();
        }

        editing.Record("curriculum.outcome_update", "LearningOutcome", outcome.Id.ToString(), before, new { outcome.Text, outcome.IsArchived });
        return await editing.OutlineAsync(strand.OfferingId, ct);
    }
}

// ---------------------------------------------------------------- ordering

public enum OrderedKind
{
    Strand,
    SubStrand,
    Outcome,
}

/// <param name="ParentId">The offering (for strands), strand (for sub-strands) or sub-strand (for outcomes).</param>
/// <param name="Ids">Every child of the parent, in the new order.</param>
[Audited("curriculum.reorder")]
public sealed record ReorderCurriculum(OrderedKind Kind, Guid ParentId, IReadOnlyList<Guid> Ids) : ICommand<SubjectOutline>;

internal sealed class ReorderCurriculumHandler(CurriculumEditing editing) : ICommandHandler<ReorderCurriculum, SubjectOutline>
{
    public async Task<Result<SubjectOutline>> Handle(ReorderCurriculum command, CancellationToken ct)
    {
        var repo = editing.Repository;
        var ids = command.Ids ?? [];
        Guid offeringId;
        switch (command.Kind)
        {
            case OrderedKind.Strand:
                if (Apply(await repo.StrandsAsync(command.ParentId, ct), ids, (s, i) => s.MoveTo(i)) is { } e1)
                {
                    return e1;
                }

                offeringId = command.ParentId;
                break;
            case OrderedKind.SubStrand:
                var strand = await repo.FindStrandAsync(command.ParentId, ct);
                if (strand is null)
                {
                    return CurriculumErrors.NotFound;
                }

                if (Apply(await repo.SubStrandsAsync(strand.Id, ct), ids, (s, i) => s.MoveTo(i)) is { } e2)
                {
                    return e2;
                }

                offeringId = strand.OfferingId;
                break;
            default:
                var sub = await repo.FindSubStrandAsync(command.ParentId, ct);
                var parent = sub is null ? null : await repo.FindStrandAsync(sub.StrandId, ct);
                if (sub is null || parent is null)
                {
                    return CurriculumErrors.NotFound;
                }

                if (Apply(await repo.OutcomesAsync(sub.Id, ct), ids, (o, i) => o.MoveTo(i)) is { } e3)
                {
                    return e3;
                }

                offeringId = parent.OfferingId;
                break;
        }

        editing.Record("curriculum.reorder", command.Kind.ToString(), command.ParentId.ToString(), null, new { Order = ids });
        return await editing.OutlineAsync(offeringId, ct);
    }

    /// <summary>The list must name exactly the current children; positions become 1, 2, 3…</summary>
    private static Error? Apply<T>(IReadOnlyList<T> children, IReadOnlyList<Guid> ids, Action<T, int> move)
        where T : AggregateRoot
    {
        if (children.Count != ids.Count || !children.Select(c => c.Id).ToHashSet().SetEquals(ids))
        {
            return CurriculumErrors.WrongSiblings;
        }

        var byId = children.ToDictionary(c => c.Id);
        for (var i = 0; i < ids.Count; i++)
        {
            move(byId[ids[i]], i + 1);
        }

        return null;
    }
}

/// <summary>After commit: drop cached curriculum reads (the command also dropped them, before saving).</summary>
internal sealed class RefreshCurriculumOnChange(ICurriculumCatalogue catalogue) : IDomainEventHandler<CurriculumChanged>
{
    public Task Handle(CurriculumChanged domainEvent, CancellationToken cancellationToken)
    {
        catalogue.Invalidate();
        return Task.CompletedTask;
    }
}
