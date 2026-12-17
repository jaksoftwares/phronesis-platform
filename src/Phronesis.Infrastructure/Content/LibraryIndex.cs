using System.Text;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Content;
using Phronesis.Domain.Content;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Content;

/// <summary>
/// SQL is assembled only from fixed fragments in this class; every value a caller supplies is a parameter.
/// Library search over the live version of every published, unarchived resource (P5.5). Words are matched with
/// PostgreSQL full-text search on a stored, weighted vector (title above description; English stems and plain
/// words, since many titles are in Kiswahili), and with trigram similarity on the title so spelling mistakes still
/// find things. Popularity is how often the resource was opened in the last 30 days.
/// </summary>
internal sealed class LibraryIndex(PhronesisDbContext db) : ILibraryIndex
{
    /// <summary>How close a misspelt word must be to a title word (pg_trgm word similarity, 0 to 1).</summary>
    public const double TypoTolerance = 0.3;

    private const string Live = """
        WITH live AS (
            SELECT r.id, r.number, v.type, v.title, v.description, r.author_user_id, u.display_name AS author_name,
                   v.grades, v.subject_codes, v.topic_ids, v.tags, v.search_vector, v.number AS version, v.published_at,
                   r.featured_at, r.access, r.preview_pages,
                   CASE WHEN v.preview_video_state = 'Ready' THEN v.preview_video_seconds END AS preview_clip_seconds,
                   (SELECT count(*) FROM content.resource_file_accesses a
                     WHERE a.resource_id = r.id AND a.at > now() - interval '30 days') AS opens
            FROM content.resources r
            JOIN content.resource_versions v ON v.resource_id = r.id AND v.number = r.published_version
            JOIN identity.users u ON u.id = r.author_user_id
            WHERE r.published_version IS NOT NULL AND r.status <> 'Archived' AND (@staff OR r.access <> 'StaffOnly')
        )
        """;

    private const string Query = "(websearch_to_tsquery('english', @q) || websearch_to_tsquery('simple', @q))";

    private const string Columns = """
        id, number, type, title, description, author_user_id, author_name, grades, subject_codes,
        version, published_at, featured_at, access, preview_pages, preview_clip_seconds
        """;

    public async Task<(IReadOnlyList<LibraryRow> Rows, long Total)> SearchAsync(
        LibraryFilter filter, LibrarySort sort, PageRequest page, bool includeStaffOnly, CancellationToken cancellationToken)
    {
        var (where, parameters) = Where(filter, includeStaffOnly);
        var rank = filter.Query is null ? "0" : $"ts_rank_cd(search_vector, {Query}) + word_similarity(@q, title)";
        var order = sort switch
        {
            LibrarySort.Relevance when filter.Query is not null => "rank DESC, published_at DESC",
            LibrarySort.Popular => "opens DESC, published_at DESC",
            LibrarySort.Title => "lower(title), published_at DESC",
            _ => "published_at DESC",
        };
        parameters.Add(new NpgsqlParameter("take", page.Size));
        parameters.Add(new NpgsqlParameter("skip", page.Skip));
        var sql = $"""
            {Live}
            SELECT {Columns}, ({rank})::float8 AS rank, count(*) OVER () AS total
            FROM live WHERE {where}
            ORDER BY {order}, number DESC
            LIMIT @take OFFSET @skip
            """;
        var rows = await db.Database.SqlQueryRaw<Row>(sql, [.. parameters]).ToListAsync(cancellationToken);
        return (rows.Select(r => r.ToRow()).ToList(), rows.FirstOrDefault()?.Total ?? await CountAsync(filter, includeStaffOnly, cancellationToken));
    }

    /// <summary>
    /// All four counts from one pass over the matching resources (one statement, not four searches: the
    /// load test showed the search and its counts were most of the library's database time).
    /// </summary>
    public async Task<LibraryFacets> FacetsAsync(LibraryFilter filter, bool includeStaffOnly, CancellationToken cancellationToken)
    {
        var (where, parameters) = Where(filter, includeStaffOnly);
        var sql = $"""
            {Live}, hit AS MATERIALIZED (SELECT type, grades, subject_codes, access FROM live WHERE {where})
            SELECT 'type' AS kind, type AS value, count(*)::int AS count FROM hit GROUP BY type
            UNION ALL SELECT 'grade', g::text, count(*)::int FROM hit, unnest(grades) g GROUP BY g
            UNION ALL SELECT 'subject', s, count(*)::int FROM hit, unnest(subject_codes) s GROUP BY s
            UNION ALL SELECT 'access', access, count(*)::int FROM hit GROUP BY access
            ORDER BY kind, count DESC, value
            """;
        var rows = await db.Database.SqlQueryRaw<Facet>(sql, [.. parameters]).ToListAsync(cancellationToken);
        IReadOnlyList<FacetCount> Of(string kind) =>
            rows.Where(r => r.Kind == kind).Select(r => new FacetCount(r.Value, r.Count)).ToList();
        return new LibraryFacets(Of("type"), Of("grade"), Of("subject"), Of("access"));
    }

    public async Task<IReadOnlyList<LibraryRow>> ListAsync(LibraryList list, int? grade, string? subject, int limit, bool includeStaffOnly, CancellationToken cancellationToken)
    {
        var (where, parameters) = Where(new LibraryFilter(null, grade, subject, null, null, null), includeStaffOnly);
        var (extra, order) = list switch
        {
            LibraryList.Featured => ("featured_at IS NOT NULL", "featured_at DESC"),
            LibraryList.Popular => ("opens > 0", "opens DESC, published_at DESC"),
            _ => ("TRUE", "published_at DESC"),
        };
        parameters.Add(new NpgsqlParameter("take", limit));
        var sql = $"""
            {Live}
            SELECT {Columns}, 0::float8 AS rank, 0::bigint AS total
            FROM live WHERE {where} AND {extra}
            ORDER BY {order}, number DESC
            LIMIT @take
            """;
        return (await db.Database.SqlQueryRaw<Row>(sql, [.. parameters]).ToListAsync(cancellationToken)).Select(r => r.ToRow()).ToList();
    }

    private async Task<long> CountAsync(LibraryFilter filter, bool includeStaffOnly, CancellationToken cancellationToken)
    {
        var (where, parameters) = Where(filter, includeStaffOnly);
        var sql = $"""{Live} SELECT count(*) AS "Value" FROM live WHERE {where}""";
        return await db.Database.SqlQueryRaw<long>(sql, [.. parameters]).SingleAsync(cancellationToken);
    }

    /// <summary>The filter as SQL with parameters; built fresh for each statement, as parameters can't be shared between commands.</summary>
    private static (string Where, List<NpgsqlParameter> Parameters) Where(LibraryFilter filter, bool includeStaffOnly)
    {
        var sql = new StringBuilder("TRUE");
        var parameters = new List<NpgsqlParameter> { new("staff", includeStaffOnly) };
        if (filter.Query is { } q)
        {
            sql.Append($" AND (search_vector @@ {Query} OR word_similarity(@q, title) >= {TypoTolerance.ToString(System.Globalization.CultureInfo.InvariantCulture)} OR lower(@q) = ANY(tags))");
            parameters.Add(new NpgsqlParameter("q", NpgsqlDbType.Text) { Value = q });
        }

        if (filter.Grade is { } grade)
        {
            sql.Append(" AND @grade = ANY(grades)");
            parameters.Add(new NpgsqlParameter("grade", grade));
        }

        if (filter.Subject is { } subject)
        {
            sql.Append(" AND @subject = ANY(subject_codes)");
            parameters.Add(new NpgsqlParameter("subject", NpgsqlDbType.Text) { Value = subject });
        }

        if (filter.Topic is { } topic)
        {
            sql.Append(" AND @topic = ANY(topic_ids)");
            parameters.Add(new NpgsqlParameter("topic", topic));
        }

        if (filter.Type is { } type)
        {
            sql.Append(" AND type = @type");
            parameters.Add(new NpgsqlParameter("type", NpgsqlDbType.Text) { Value = type.ToString() });
        }

        if (filter.Access is { } access)
        {
            sql.Append(" AND access = @access");
            parameters.Add(new NpgsqlParameter("access", NpgsqlDbType.Text) { Value = access.ToString() });
        }

        return (sql.ToString(), parameters);
    }

    private sealed class Row
    {
        public Guid Id { get; set; }

        public int Number { get; set; }

        public string Type { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string? Description { get; set; }

        public Guid AuthorUserId { get; set; }

        public string AuthorName { get; set; } = string.Empty;

        public int[] Grades { get; set; } = [];

        public string[] SubjectCodes { get; set; } = [];

        public int Version { get; set; }

        public DateTimeOffset PublishedAt { get; set; }

        public DateTimeOffset? FeaturedAt { get; set; }

        public string Access { get; set; } = string.Empty;

        public int? PreviewPages { get; set; }

        public int? PreviewClipSeconds { get; set; }

        public double Rank { get; set; }

        public long Total { get; set; }

        public LibraryRow ToRow() => new(
            Id, Number, Enum.Parse<ResourceType>(Type), Title, Description, AuthorUserId, AuthorName, Grades, SubjectCodes, Version,
            PublishedAt, FeaturedAt, Enum.Parse<AccessLevel>(Access), PreviewPages, PreviewClipSeconds);
    }

    private sealed class Facet
    {
        public string Kind { get; set; } = string.Empty;

        public string Value { get; set; } = string.Empty;

        public int Count { get; set; }
    }
}
