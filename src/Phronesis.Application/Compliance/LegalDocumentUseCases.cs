using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Domain.Compliance;

namespace Phronesis.Application.Compliance;

public interface ILegalDocumentRepository
{
    Task<LegalDocument?> CurrentAsync(LegalDocumentKind kind, CancellationToken cancellationToken);

    Task<LegalDocument?> FindAsync(LegalDocumentKind kind, int version, CancellationToken cancellationToken);

    /// <summary>Every version the person has accepted, with when.</summary>
    Task<IReadOnlyList<AcceptanceRecord>> AcceptancesForAsync(Guid userId, CancellationToken cancellationToken);

    Task<IReadOnlyList<LegalDocument>> CurrentOfEachKindAsync(CancellationToken cancellationToken);

    /// <summary>The current version of each published kind, in the order of the kinds, without reading the texts.</summary>
    Task<IReadOnlyList<LegalDocumentSummary>> CurrentSummariesAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<LegalDocument>> ListAsync(CancellationToken cancellationToken);

    /// <summary>IDs of the documents (exact versions) the person has accepted.</summary>
    Task<IReadOnlySet<Guid>> AcceptedDocumentIdsAsync(Guid userId, CancellationToken cancellationToken);

    void Add(LegalDocument document);

    void Add(AgreementAcceptance acceptance);
}

/// <summary>URL slugs for document kinds, e.g. <c>terms</c> or <c>teacher-agreement</c>.</summary>
public static class LegalDocumentSlugs
{
    public static string Of(LegalDocumentKind kind) => kind switch
    {
        LegalDocumentKind.Terms => "terms",
        LegalDocumentKind.Privacy => "privacy",
        LegalDocumentKind.TeacherAgreement => "teacher-agreement",
        LegalDocumentKind.Refunds => "refunds",
        LegalDocumentKind.Safeguarding => "safeguarding",
        LegalDocumentKind.ExamLicence => "exam-licence",
        LegalDocumentKind.Cookies => "cookies",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static LegalDocumentKind? Parse(string? slug) => slug switch
    {
        "terms" => LegalDocumentKind.Terms,
        "privacy" => LegalDocumentKind.Privacy,
        "teacher-agreement" => LegalDocumentKind.TeacherAgreement,
        "refunds" => LegalDocumentKind.Refunds,
        "safeguarding" => LegalDocumentKind.Safeguarding,
        "exam-licence" => LegalDocumentKind.ExamLicence,
        "cookies" => LegalDocumentKind.Cookies,
        _ => null,
    };
}

public sealed record LegalDocumentResponse(
    LegalDocumentKind Kind, int Version, string Title, string Body, string? ChangeSummary, DateTimeOffset PublishedAt);

public sealed record LegalDocumentSummary(LegalDocumentKind Kind, int Version, string Title, string? ChangeSummary, DateTimeOffset PublishedAt);

public sealed record AcceptanceRecord(LegalDocumentKind Kind, int Version, string Title, DateTimeOffset AcceptedAt);

/// <param name="IsCurrent">This is the version in force now (false once a newer one is published).</param>
public sealed record AcceptedAgreement(LegalDocumentKind Kind, int Version, string Title, DateTimeOffset AcceptedAt, bool IsCurrent);

/// <summary>A current document the person has not accepted yet (new account, or a new version since).</summary>
public sealed record PendingAgreement(LegalDocumentKind Kind, int Version, string Title, string? ChangeSummary);

public static class LegalErrors
{
    public static readonly Error NotPublished =
        Error.NotFound("legal.not_published", "This document has not been published.");

    public static readonly Error OutdatedVersion = new ValidationError(new Dictionary<string, string[]>
    {
        ["agreements"] = ["This document has just been updated. Please read the current version and accept it."],
    });
}

/// <summary>Public: the documents published so far at their current version, without their text, so pages link only to those that exist.</summary>
public sealed record ListPublishedLegalDocuments : IQuery<IReadOnlyList<LegalDocumentSummary>>;

internal sealed class ListPublishedLegalDocumentsHandler(ILegalDocumentRepository documents)
    : IQueryHandler<ListPublishedLegalDocuments, IReadOnlyList<LegalDocumentSummary>>
{
    public async Task<Result<IReadOnlyList<LegalDocumentSummary>>> Handle(ListPublishedLegalDocuments query, CancellationToken cancellationToken) =>
        Result.Success(await documents.CurrentSummariesAsync(cancellationToken));
}

/// <summary>Public: the current version of a document, for the legal pages and the sign-up form.</summary>
public sealed record GetCurrentLegalDocument(LegalDocumentKind Kind) : IQuery<LegalDocumentResponse>;

internal sealed class GetCurrentLegalDocumentHandler(ILegalDocumentRepository documents)
    : IQueryHandler<GetCurrentLegalDocument, LegalDocumentResponse>
{
    public async Task<Result<LegalDocumentResponse>> Handle(GetCurrentLegalDocument query, CancellationToken cancellationToken) =>
        await documents.CurrentAsync(query.Kind, cancellationToken) is { } d
            ? new LegalDocumentResponse(d.Kind, d.Version, d.Title, d.Body, d.ChangeSummary, d.PublishedAt)
            : LegalErrors.NotPublished;
}

/// <summary>Public: one exact version, so anyone can read what they (or others) agreed to at the time.</summary>
public sealed record GetLegalDocumentVersion(LegalDocumentKind Kind, int Version) : IQuery<LegalDocumentResponse>;

internal sealed class GetLegalDocumentVersionHandler(ILegalDocumentRepository documents)
    : IQueryHandler<GetLegalDocumentVersion, LegalDocumentResponse>
{
    public async Task<Result<LegalDocumentResponse>> Handle(GetLegalDocumentVersion query, CancellationToken cancellationToken) =>
        query.Version > 0 && await documents.FindAsync(query.Kind, query.Version, cancellationToken) is { } d
            ? new LegalDocumentResponse(d.Kind, d.Version, d.Title, d.Body, d.ChangeSummary, d.PublishedAt)
            : LegalErrors.NotPublished;
}

/// <summary>The signed-in person's accepted agreements, newest first.</summary>
public sealed record ListMyAgreements : IQuery<IReadOnlyList<AcceptedAgreement>>;

internal sealed class ListMyAgreementsHandler(ILegalDocumentRepository documents, ICurrentUser user)
    : IQueryHandler<ListMyAgreements, IReadOnlyList<AcceptedAgreement>>
{
    public async Task<Result<IReadOnlyList<AcceptedAgreement>>> Handle(ListMyAgreements query, CancellationToken cancellationToken)
    {
        var current = (await documents.CurrentOfEachKindAsync(cancellationToken)).ToDictionary(d => d.Kind, d => d.Version);
        IReadOnlyList<AcceptedAgreement> result = (await documents.AcceptancesForAsync(user.RequiredUserId, cancellationToken))
            .OrderByDescending(a => a.AcceptedAt).ThenBy(a => a.Kind)
            .Select(a => new AcceptedAgreement(a.Kind, a.Version, a.Title, a.AcceptedAt, current.GetValueOrDefault(a.Kind) == a.Version))
            .ToList();
        return Result.Success(result);
    }
}

/// <summary>Staff Console: every version ever published, newest first.</summary>
public sealed record ListLegalDocuments : IQuery<IReadOnlyList<LegalDocumentSummary>>;

internal sealed class ListLegalDocumentsHandler(ILegalDocumentRepository documents)
    : IQueryHandler<ListLegalDocuments, IReadOnlyList<LegalDocumentSummary>>
{
    public async Task<Result<IReadOnlyList<LegalDocumentSummary>>> Handle(ListLegalDocuments query, CancellationToken cancellationToken)
    {
        IReadOnlyList<LegalDocumentSummary> result = (await documents.ListAsync(cancellationToken))
            .OrderBy(d => d.Kind).ThenByDescending(d => d.Version)
            .Select(d => new LegalDocumentSummary(d.Kind, d.Version, d.Title, d.ChangeSummary, d.PublishedAt))
            .ToList();
        return Result.Success(result);
    }
}

[Audited("legal.publish")]
public sealed record PublishLegalDocument(LegalDocumentKind Kind, string Title, string Body, string? ChangeSummary)
    : ICommand<LegalDocumentResponse>;

internal sealed class PublishLegalDocumentValidator : AbstractValidator<PublishLegalDocument>
{
    public PublishLegalDocumentValidator() => RuleFor(c => c.Kind).IsInEnum();
}

internal sealed class PublishLegalDocumentHandler(
    ILegalDocumentRepository documents,
    IAuditTrail audit,
    ICurrentUser user,
    IClock clock) : ICommandHandler<PublishLegalDocument, LegalDocumentResponse>
{
    public async Task<Result<LegalDocumentResponse>> Handle(PublishLegalDocument command, CancellationToken cancellationToken)
    {
        var current = await documents.CurrentAsync(command.Kind, cancellationToken);
        var published = LegalDocument.Publish(command.Kind, current, command.Title, command.Body, command.ChangeSummary, user.RequiredUserId, clock.UtcNow);
        if (published.IsFailure)
        {
            return published.Error;
        }

        var d = published.Value;
        documents.Add(d);
        audit.Record("legal.publish", nameof(LegalDocument), $"{LegalDocumentSlugs.Of(d.Kind)}/v{d.Version}",
            before: current is null ? null : new { current.Version, current.Title },
            after: new { d.Version, d.Title, d.ChangeSummary });
        return new LegalDocumentResponse(d.Kind, d.Version, d.Title, d.Body, d.ChangeSummary, d.PublishedAt);
    }
}

/// <summary>Which current documents a person still has to accept.</summary>
public sealed class AgreementStatus(ILegalDocumentRepository documents)
{
    public async Task<IReadOnlyList<PendingAgreement>> PendingForAsync(Guid userId, CancellationToken cancellationToken)
    {
        var current = await ForEveryoneAsync(cancellationToken);
        if (current.Count == 0)
        {
            return [];
        }

        var accepted = await documents.AcceptedDocumentIdsAsync(userId, cancellationToken);
        return current.Where(d => !accepted.Contains(d.Id))
            .OrderBy(d => d.Kind)
            .Select(d => new PendingAgreement(d.Kind, d.Version, d.Title, d.ChangeSummary))
            .ToList();
    }

    /// <summary>
    /// Records acceptance of the current versions. Every current document the person has not accepted must
    /// be named at its current version, and any document named must be at its current version; anything
    /// else means the person read an older text, so nothing is recorded.
    /// </summary>
    public async Task<Error?> AcceptAsync(
        Guid userId, IReadOnlyDictionary<LegalDocumentKind, int> versions, DateTimeOffset at, string? ip, string? userAgent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(versions);
        var current = (await ForEveryoneAsync(cancellationToken)).ToDictionary(d => d.Kind);
        var accepted = await documents.AcceptedDocumentIdsAsync(userId, cancellationToken);
        var pending = current.Values.Where(d => !accepted.Contains(d.Id)).ToList();

        var namesOutdated = versions.Any(v => !current.TryGetValue(v.Key, out var d) || d.Version != v.Value);
        var missesPending = pending.Any(d => !versions.ContainsKey(d.Kind));
        if (namesOutdated || missesPending)
        {
            return LegalErrors.OutdatedVersion;
        }

        foreach (var document in pending)
        {
            documents.Add(AgreementAcceptance.Record(userId, document, at, ip, userAgent));
        }

        return null;
    }

    /// <summary>The current version of one document, e.g. the teacher agreement; null if never published.</summary>
    public async Task<LegalDocument?> CurrentAsync(LegalDocumentKind kind, CancellationToken cancellationToken) =>
        (await documents.CurrentOfEachKindAsync(cancellationToken)).FirstOrDefault(d => d.Kind == kind);

    /// <summary>
    /// Records acceptance of one document that only some people accept (the teacher agreement). The version
    /// must be the current one, or the person read an older text and nothing is recorded.
    /// </summary>
    public async Task<Error?> AcceptOneAsync(
        Guid userId, LegalDocumentKind kind, int version, DateTimeOffset at, string? ip, string? userAgent, CancellationToken cancellationToken)
    {
        var current = await CurrentAsync(kind, cancellationToken);
        if (current is null)
        {
            return LegalErrors.NotPublished;
        }

        if (current.Version != version)
        {
            return LegalErrors.OutdatedVersion;
        }

        if (!(await documents.AcceptedDocumentIdsAsync(userId, cancellationToken)).Contains(current.Id))
        {
            documents.Add(AgreementAcceptance.Record(userId, current, at, ip, userAgent));
        }

        return null;
    }

    // Only the terms and privacy notice are everyone's; the teacher agreement is accepted at onboarding, the rest by no one.
    private async Task<IReadOnlyList<LegalDocument>> ForEveryoneAsync(CancellationToken cancellationToken) =>
        (await documents.CurrentOfEachKindAsync(cancellationToken)).Where(d => LegalDocumentKinds.IsForEveryone(d.Kind)).ToList();
}

public sealed record AgreementVersion(LegalDocumentKind Kind, int Version);

/// <summary>The signed-in person accepts the current terms and privacy notice (after an update).</summary>
public sealed record AcceptAgreements(IReadOnlyList<AgreementVersion> Agreements) : ICommand<Unit>;

internal sealed class AcceptAgreementsValidator : AbstractValidator<AcceptAgreements>
{
    public AcceptAgreementsValidator() =>
        RuleFor(c => c.Agreements).NotNull().Must(a => a.Select(x => x.Kind).Distinct().Count() == a.Count)
            .WithMessage("Each document may be accepted once.");
}

internal sealed class AcceptAgreementsHandler(AgreementStatus agreements, ICurrentUser user, IRequestContext request, IClock clock)
    : ICommandHandler<AcceptAgreements, Unit>
{
    public async Task<Result<Unit>> Handle(AcceptAgreements command, CancellationToken cancellationToken)
    {
        var error = await agreements.AcceptAsync(
            user.RequiredUserId,
            command.Agreements.ToDictionary(a => a.Kind, a => a.Version),
            clock.UtcNow,
            request.IpAddress,
            request.UserAgent,
            cancellationToken);
        return error is null ? Unit.Value : error;
    }
}
