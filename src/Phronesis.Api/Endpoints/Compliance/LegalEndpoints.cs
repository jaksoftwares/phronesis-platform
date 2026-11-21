using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Compliance;
using Phronesis.Domain.Common;

namespace Phronesis.Api.Endpoints.Compliance;

public sealed record AcceptAgreementsRequest(IReadOnlyList<AgreementVersion> Agreements);

internal sealed class LegalEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        api.MapGet("/legal/{kind}", async (string kind, IQueryHandler<GetCurrentLegalDocument, LegalDocumentResponse> handler, CancellationToken ct) =>
                LegalDocumentSlugs.Parse(kind) is { } k
                    ? (await handler.Handle(new GetCurrentLegalDocument(k), ct)).ToOk()
                    : Result.Failure(LegalErrors.NotPublished).ToProblem())
            .AllowAnonymous()
            .WithTags("Legal")
            .WithName("GetLegalDocument")
            .WithSummary("The current terms of use (terms) or privacy notice (privacy)")
            .Produces<LegalDocumentResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        api.MapGet("/legal/{kind}/versions/{version:int}", async (string kind, int version, IQueryHandler<GetLegalDocumentVersion, LegalDocumentResponse> handler, CancellationToken ct) =>
                LegalDocumentSlugs.Parse(kind) is { } k
                    ? (await handler.Handle(new GetLegalDocumentVersion(k, version), ct)).ToOk()
                    : Result.Failure(LegalErrors.NotPublished).ToProblem())
            .AllowAnonymous()
            .WithTags("Legal")
            .WithName("GetLegalDocumentVersion")
            .WithSummary("One published version of the terms or privacy notice, current or not")
            .Produces<LegalDocumentResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        api.MapGet("/me/agreements", async (IQueryHandler<ListMyAgreements, IReadOnlyList<AcceptedAgreement>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyAgreements(), ct)).ToOk())
            .RequireAuthorization(Policies.Authenticated)
            .WithTags("Legal")
            .WithName("ListMyAgreements")
            .WithSummary("The versions of the terms and privacy notice you have accepted, newest first")
            .Produces<IReadOnlyList<AcceptedAgreement>>();

        api.MapPost("/me/agreements", async (AcceptAgreementsRequest body, ICommandHandler<AcceptAgreements, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new AcceptAgreements(body.Agreements ?? []), ct)).ToNoContent())
            .RequireAuthorization(Policies.Authenticated)
            .WithTags("Legal")
            .WithName("AcceptAgreements")
            .WithSummary("Accept the current versions of the terms and privacy notice")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesValidationProblem();

        var admin = api.MapGroup("/admin/legal-documents").WithTags("Legal").RequirePermission(Permissions.Legal.Publish);

        admin.MapGet("/", async (IQueryHandler<ListLegalDocuments, IReadOnlyList<LegalDocumentSummary>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListLegalDocuments(), ct)).ToOk())
            .WithName("ListLegalDocuments")
            .WithSummary("Every published version, newest first")
            .Produces<IReadOnlyList<LegalDocumentSummary>>();

        admin.MapPost("/", async (PublishLegalDocument body, ICommandHandler<PublishLegalDocument, LegalDocumentResponse> handler, CancellationToken ct) =>
                (await handler.Handle(body, ct)).ToCreated(d => $"/api/v1/legal/{LegalDocumentSlugs.Of(d.Kind)}"))
            .WithName("PublishLegalDocument")
            .WithSummary("Publish a new version (everyone is asked to accept it; audited)")
            .Produces<LegalDocumentResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem();
    }
}
