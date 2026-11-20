using Microsoft.AspNetCore.Mvc;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;

namespace Phronesis.Api.Errors;

/// <summary>Collection response envelope: <c>{ "data": [...], "meta": { "pagination": {...} } }</c>.</summary>
public sealed record PageEnvelope<T>(IReadOnlyList<T> Data, PageMeta Meta);

public sealed record PageMeta(Pagination Pagination);

public sealed record Pagination(int Page, int Size, long TotalItems, int TotalPages);

/// <summary>
/// The one way endpoints turn a <see cref="Result"/> into HTTP. Single resources are returned as the body;
/// collections use <see cref="PageEnvelope{T}"/>; failures become ProblemDetails.
/// </summary>
public static class ApiResults
{
    public static IResult ToOk<T>(this Result<T> result) =>
        result.IsSuccess ? TypedResults.Ok(result.Value) : result.ToProblem();

    public static IResult ToCreated<T>(this Result<T> result, Func<T, string> location)
    {
        ArgumentNullException.ThrowIfNull(location);
        return result.IsSuccess ? TypedResults.Created(location(result.Value), result.Value) : result.ToProblem();
    }

    public static IResult ToNoContent(this Result result) =>
        result.IsSuccess ? TypedResults.NoContent() : result.ToProblem();

    public static IResult ToPage<T>(this Result<PagedResult<T>> result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.IsFailure)
        {
            return result.ToProblem();
        }

        var page = result.Value;
        return TypedResults.Ok(new PageEnvelope<T>(
            page.Items,
            new PageMeta(new Pagination(page.Page, page.Size, page.TotalItems, page.TotalPages))));
    }

    public static IResult ToProblem(this Result result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.IsSuccess)
        {
            throw new InvalidOperationException("A successful result cannot be converted to a problem.");
        }

        var error = result.Error;
        var status = StatusFor(error.Kind);

        if (error is ValidationError validation)
        {
            var problem = new HttpValidationProblemDetails(validation.Errors.ToDictionary(e => e.Key, e => e.Value))
            {
                Status = status,
                Title = error.Message,
                Extensions = { ["code"] = error.Code },
            };
            return TypedResults.Problem(problem);
        }

        return TypedResults.Problem(new ProblemDetails
        {
            Status = status,
            Title = error.Message,
            Extensions = { ["code"] = error.Code },
        });
    }

    internal static int StatusFor(ErrorKind kind) => kind switch
    {
        ErrorKind.Validation => StatusCodes.Status400BadRequest,
        ErrorKind.NotFound => StatusCodes.Status404NotFound,
        ErrorKind.Conflict => StatusCodes.Status409Conflict,
        ErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
        ErrorKind.Forbidden => StatusCodes.Status403Forbidden,
        // A business rule refused an otherwise valid request.
        ErrorKind.Failure => StatusCodes.Status422UnprocessableEntity,
        _ => StatusCodes.Status500InternalServerError,
    };
}
