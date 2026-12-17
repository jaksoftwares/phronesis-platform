using Phronesis.Domain.Common;

namespace Phronesis.Domain.Compliance;

/// <summary>Legal documents Phronesis publishes. See <see cref="LegalDocumentKinds"/> for who accepts which.</summary>
public enum LegalDocumentKind
{
    Terms,
    Privacy,

    /// <summary>Conduct, safeguarding and the content licence. Accepted by approved teachers during onboarding.</summary>
    TeacherAgreement,

    /// <summary>When money is returned. Published for everyone to read; no one is asked to accept it.</summary>
    Refunds,

    /// <summary>How Phronesis keeps learners safe. Published to read only.</summary>
    Safeguarding,

    /// <summary>What a buyer may do with an exam paper. Published to read only.</summary>
    ExamLicence,

    /// <summary>What the website stores on a visitor's device. Published to read only.</summary>
    Cookies,
}

public static class LegalDocumentKinds
{
    /// <summary>Accepted by everyone, at sign-up and again whenever a new version is published.</summary>
    public static readonly IReadOnlyList<LegalDocumentKind> ForEveryone = [LegalDocumentKind.Terms, LegalDocumentKind.Privacy];

    public static bool IsForEveryone(LegalDocumentKind kind) => ForEveryone.Contains(kind);
}

/// <summary>
/// One published version of a legal document (terms of use, privacy notice). Versions are immutable:
/// a change is a new version, which those who accept that document are asked to accept again. The text is
/// written by Phronesis (and its lawyer), never by the developers, so nothing exists until published.
/// </summary>
public sealed class LegalDocument : AggregateRoot
{
    public const int MaxTitleLength = 200;
    public const int MaxSummaryLength = 1000;

    /// <summary>About 50 pages of text; anything longer is almost certainly a paste error.</summary>
    public const int MaxBodyLength = 200_000;

    private LegalDocument()
    {
    }

    private LegalDocument(LegalDocumentKind kind, int version, string title, string body, string? changeSummary, Guid publishedBy, DateTimeOffset at)
    {
        Kind = kind;
        Version = version;
        Title = title;
        Body = body;
        ChangeSummary = changeSummary;
        PublishedBy = publishedBy;
        PublishedAt = at;
    }

    public LegalDocumentKind Kind { get; private set; }

    /// <summary>1, 2, 3… per kind.</summary>
    public int Version { get; private set; }

    public string Title { get; private set; } = string.Empty;

    /// <summary>Markdown (headings, paragraphs, lists, links). Rendered without raw HTML.</summary>
    public string Body { get; private set; } = string.Empty;

    /// <summary>What changed since the previous version, shown when people are asked to accept again.</summary>
    public string? ChangeSummary { get; private set; }

    public Guid PublishedBy { get; private set; }

    public DateTimeOffset PublishedAt { get; private set; }

    /// <param name="current">The latest published version of this kind, or null for the first.</param>
    public static Result<LegalDocument> Publish(
        LegalDocumentKind kind, LegalDocument? current, string title, string body, string? changeSummary, Guid publishedBy, DateTimeOffset at)
    {
        if (current is not null && current.Kind != kind)
        {
            throw new ArgumentException("The current version must be of the same kind.", nameof(current));
        }

        var errors = new Dictionary<string, string[]>();
        title = title?.Trim() ?? string.Empty;
        body = body?.Trim() ?? string.Empty;
        changeSummary = string.IsNullOrWhiteSpace(changeSummary) ? null : changeSummary.Trim();

        if (title.Length is 0 or > MaxTitleLength)
        {
            errors["title"] = [$"Enter a title of up to {MaxTitleLength} characters."];
        }

        if (body.Length is 0 or > MaxBodyLength)
        {
            errors["body"] = ["Enter the full text of the document."];
        }

        if (current is not null && changeSummary is null)
        {
            errors["changeSummary"] = ["Say what changed since the last version."];
        }
        else if (changeSummary is { Length: > MaxSummaryLength })
        {
            errors["changeSummary"] = [$"Keep the summary to {MaxSummaryLength} characters."];
        }

        if (current is not null && current.Body == body && current.Title == title)
        {
            errors["body"] = ["This is the same as the current version."];
        }

        if (errors.Count > 0)
        {
            return new ValidationError(errors);
        }

        var document = new LegalDocument(kind, (current?.Version ?? 0) + 1, title, body, changeSummary, publishedBy, at);
        document.Raise(new LegalDocumentPublished(document.Id, kind, document.Version, at));
        return document;
    }
}

public sealed record LegalDocumentPublished(Guid DocumentId, LegalDocumentKind Kind, int Version, DateTimeOffset At) : DomainEvent(At);

/// <summary>Proof that a person accepted a specific version: who, which version, when and from where.</summary>
public sealed class AgreementAcceptance : Entity
{
    private AgreementAcceptance()
    {
    }

    private AgreementAcceptance(Guid userId, LegalDocument document, DateTimeOffset at, string? ipAddress, string? userAgent)
    {
        UserId = userId;
        LegalDocumentId = document.Id;
        Kind = document.Kind;
        Version = document.Version;
        AcceptedAt = at;
        IpAddress = ipAddress is { Length: > 45 } ? ipAddress[..45] : ipAddress;
        UserAgent = userAgent is { Length: > 300 } ? userAgent[..300] : userAgent;
    }

    public Guid UserId { get; private set; }

    public Guid LegalDocumentId { get; private set; }

    public LegalDocumentKind Kind { get; private set; }

    public int Version { get; private set; }

    public DateTimeOffset AcceptedAt { get; private set; }

    public string? IpAddress { get; private set; }

    public string? UserAgent { get; private set; }

    public static AgreementAcceptance Record(Guid userId, LegalDocument document, DateTimeOffset at, string? ipAddress, string? userAgent)
    {
        ArgumentNullException.ThrowIfNull(document);
        return new AgreementAcceptance(userId, document, at, ipAddress, userAgent);
    }
}
