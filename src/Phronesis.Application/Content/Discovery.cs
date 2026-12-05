using Phronesis.Application.Abstractions;
using Phronesis.Application.Academic;
using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Content;

public enum LibrarySort
{
    /// <summary>Best match first (newest first when there is no search text).</summary>
    Relevance,
    Newest,

    /// <summary>Most opened in the last 30 days.</summary>
    Popular,
    Title,
}

public enum LibraryList
{
    /// <summary>Chosen by content staff, most recently featured first.</summary>
    Featured,

    /// <summary>Most recently published.</summary>
    Recent,

    /// <summary>Most opened in the last 30 days.</summary>
    Popular,
}

/// <param name="Query">Words to look for in titles, descriptions and tags; spelling mistakes are tolerated.</param>
public sealed record LibraryFilter(string? Query, int? Grade, string? Subject, Guid? Topic, ResourceType? Type, AccessLevel? Access);

/// <summary>A published resource's live version as the library index holds it.</summary>
public sealed record LibraryRow(
    Guid Id, int Number, ResourceType Type, string Title, string? Description, Guid AuthorUserId, string AuthorName,
    IReadOnlyList<int> Grades, IReadOnlyList<string> SubjectCodes, int Version, DateTimeOffset PublishedAt, DateTimeOffset? FeaturedAt,
    AccessLevel Access, int? PreviewPages, int? PreviewClipSeconds);

public sealed record FacetCount(string Value, int Count);

/// <summary>How many results each filter value would give, for the current search.</summary>
public sealed record LibraryFacets(IReadOnlyList<FacetCount> Types, IReadOnlyList<FacetCount> Grades, IReadOnlyList<FacetCount> Subjects, IReadOnlyList<FacetCount> Access);

/// <summary>The search over published resources (P5.5): PostgreSQL full-text search with weights, and trigram matching for typos.</summary>
public interface ILibraryIndex
{
    Task<(IReadOnlyList<LibraryRow> Rows, long Total)> SearchAsync(LibraryFilter filter, LibrarySort sort, PageRequest page, bool includeStaffOnly, CancellationToken cancellationToken);

    Task<LibraryFacets> FacetsAsync(LibraryFilter filter, bool includeStaffOnly, CancellationToken cancellationToken);

    Task<IReadOnlyList<LibraryRow>> ListAsync(LibraryList list, int? grade, string? subject, int limit, bool includeStaffOnly, CancellationToken cancellationToken);
}

/// <summary>A search result or list entry: what learners see on a resource card, with what they may open.</summary>
public sealed record LibraryCard(
    Guid Id,
    string Reference,
    ResourceType Type,
    string Title,
    string? Summary,
    ResourceAuthor Author,
    IReadOnlyList<int> Grades,
    IReadOnlyList<ClassifiedSubject> Subjects,
    DateTimeOffset PublishedAt,
    bool Featured,
    AccessDecision Access);

public sealed record LibrarySearchResult(IReadOnlyList<LibraryCard> Items, int Page, int Size, long Total, LibraryFacets Facets);

/// <summary>Turns index rows into cards: subject names and, per card, what the viewer may open.</summary>
internal sealed class LibraryCards(ResourceAccessPolicy policy, ICurriculumCatalogue catalogue)
{
    public const int SummaryLength = 200;

    public bool IncludeStaffOnly => policy.IsStaff;

    public async Task<IReadOnlyList<LibraryCard>> CardsAsync(IEnumerable<LibraryRow> rows, CancellationToken ct)
    {
        var snapshot = await catalogue.CurrentAsync(ct);
        var cards = new List<LibraryCard>();
        foreach (var row in rows)
        {
            var decision = await policy.DecideAsync(row.Access, row.AuthorUserId, row.Grades, row.PreviewPages, row.PreviewClipSeconds, ct);
            if (decision is null)
            {
                continue;
            }

            var summary = row.Description is { Length: > SummaryLength } d ? d[..SummaryLength].TrimEnd() + "…" : row.Description;
            cards.Add(new LibraryCard(
                row.Id, $"R{row.Number:D6}", row.Type, row.Title, summary, new ResourceAuthor(row.AuthorUserId, row.AuthorName), row.Grades,
                row.SubjectCodes.Select(c => new ClassifiedSubject(c, snapshot.FindSubject(c)?.Name ?? c)).ToList(),
                row.PublishedAt, row.FeaturedAt is not null, decision));
        }

        return cards;
    }
}

/// <summary>Searches published resources: words (typos tolerated), filters, sorting, and how many results each filter value has.</summary>
public sealed record SearchLibrary(
    string? Query, int? Grade, string? Subject, Guid? Topic, ResourceType? Type, AccessLevel? Access, LibrarySort Sort = LibrarySort.Relevance,
    int Page = 1, int Size = PageRequest.DefaultSize) : IQuery<LibrarySearchResult>;

internal sealed class SearchLibraryHandler(ILibraryIndex index, LibraryCards cards) : IQueryHandler<SearchLibrary, LibrarySearchResult>
{
    public const int MaxQueryLength = 200;

    public async Task<Result<LibrarySearchResult>> Handle(SearchLibrary q, CancellationToken cancellationToken)
    {
        var text = string.IsNullOrWhiteSpace(q.Query) ? null : q.Query.Trim();
        if (text is { Length: > MaxQueryLength })
        {
            return ContentErrors.Invalid("q", $"Search with up to {MaxQueryLength} characters.");
        }

        var filter = new LibraryFilter(text, q.Grade, string.IsNullOrWhiteSpace(q.Subject) ? null : q.Subject.Trim(), q.Topic, q.Type, q.Access);
        var page = new PageRequest(q.Page, q.Size);
        var (rows, total) = await index.SearchAsync(filter, q.Sort, page, cards.IncludeStaffOnly, cancellationToken);
        var facets = await index.FacetsAsync(filter, cards.IncludeStaffOnly, cancellationToken);
        return new LibrarySearchResult(await cards.CardsAsync(rows, cancellationToken), page.Page, page.Size, total, facets);
    }
}

/// <summary>Featured, recently published or popular resources, optionally for one grade or subject.</summary>
public sealed record GetLibraryList(LibraryList List, int? Grade, string? Subject, int Limit = 12) : IQuery<IReadOnlyList<LibraryCard>>;

internal sealed class GetLibraryListHandler(ILibraryIndex index, LibraryCards cards) : IQueryHandler<GetLibraryList, IReadOnlyList<LibraryCard>>
{
    public const int MaxLimit = 50;

    public async Task<Result<IReadOnlyList<LibraryCard>>> Handle(GetLibraryList q, CancellationToken cancellationToken)
    {
        var rows = await index.ListAsync(q.List, q.Grade, string.IsNullOrWhiteSpace(q.Subject) ? null : q.Subject.Trim(),
            Math.Clamp(q.Limit, 1, MaxLimit), cards.IncludeStaffOnly, cancellationToken);
        return Result.Success(await cards.CardsAsync(rows, cancellationToken));
    }
}

/// <summary>Features a resource in the library, or stops featuring it. Content staff; takes effect at once.</summary>
[Audited("content.featured_set")]
public sealed record SetResourceFeatured(Guid Id, bool Featured) : ICommand<ResourceDetail>;

internal sealed class SetResourceFeaturedHandler(ResourceEditing editing, IClock clock) : ICommandHandler<SetResourceFeatured, ResourceDetail>
{
    public async Task<Result<ResourceDetail>> Handle(SetResourceFeatured command, CancellationToken ct)
    {
        var resource = await editing.Repository.FindAsync(command.Id, ct);
        if (resource is null || !editing.Access.IsStaff)
        {
            return ContentErrors.NotFound;
        }

        var set = resource.SetFeatured(command.Featured, clock.UtcNow);
        return set.IsFailure ? set.Error : await editing.SavedAsync("content.featured_set", resource, null, new { command.Featured }, ct);
    }
}
