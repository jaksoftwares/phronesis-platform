using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Phronesis.Shared;

namespace Phronesis.Api.Errors;

internal static class ProblemDetailsSetup
{
    /// <summary>
    /// Every error response is RFC 9457 ProblemDetails with a stable <c>code</c> and a <c>traceId</c>,
    /// including bodiless 401/403/404/429 responses from middleware.
    /// </summary>
    public static IServiceCollection AddPhronesisProblemDetails(this IServiceCollection services)
    {
        services.AddProblemDetails(o => o.CustomizeProblemDetails = ctx =>
        {
            var problem = ctx.ProblemDetails;
            // Same value as the X-Correlation-Id response header, logs and audit entries.
            problem.Extensions["traceId"] = ctx.HttpContext.TraceIdentifier;
            problem.Extensions.TryAdd("code", DefaultCode(problem.Status ?? ctx.HttpContext.Response.StatusCode));
            problem.Instance ??= ctx.HttpContext.Request.Path;
        });
        services.AddExceptionHandler<GlobalExceptionHandler>();
        return services;
    }

    internal static string DefaultCode(int status) => status switch
    {
        StatusCodes.Status400BadRequest => ErrorCodes.BadRequest,
        StatusCodes.Status401Unauthorized => ErrorCodes.Unauthenticated,
        StatusCodes.Status403Forbidden => ErrorCodes.Forbidden,
        StatusCodes.Status404NotFound => ErrorCodes.NotFound,
        StatusCodes.Status409Conflict => ErrorCodes.Conflict,
        StatusCodes.Status429TooManyRequests => ErrorCodes.RateLimited,
        _ => ErrorCodes.Unexpected,
    };
}

/// <summary>
/// Last line of defence. Unexpected exceptions are logged with the trace ID and returned as a generic 500;
/// exception details never reach the client, in any environment.
/// </summary>
internal sealed partial class GlobalExceptionHandler(IProblemDetailsService problems, ILogger<GlobalExceptionHandler> logger)
    : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var (status, code, title) = exception switch
        {
            BadHttpRequestException bad => (bad.StatusCode, ErrorCodes.BadRequest, "The request could not be read."),
            OperationCanceledException when httpContext.RequestAborted.IsCancellationRequested =>
                (499, ErrorCodes.Unexpected, "The client closed the request."),
            // Text PostgreSQL can't store (a zero byte): the sender's mistake, not ours.
            _ when HasUnstorableText(exception) => (StatusCodes.Status400BadRequest, ErrorCodes.BadRequest, "The request contains characters that can't be used."),
            _ => (StatusCodes.Status500InternalServerError, ErrorCodes.Unexpected, "An unexpected error occurred."),
        };

        if (status >= 500)
        {
            LogUnhandled(logger, exception, httpContext.Request.Method, httpContext.Request.Path);
        }

        httpContext.Response.StatusCode = status;
        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            Exception = exception,
            ProblemDetails = new ProblemDetails
            {
                Status = status,
                Title = title,
                Extensions = { ["code"] = code },
            },
        });
    }

    private static bool HasUnstorableText(Exception? exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is System.Data.Common.DbException { SqlState: "22021" or "22P05" })
            {
                return true;
            }
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled exception for {Method} {Path}")]
    private static partial void LogUnhandled(ILogger logger, Exception exception, string method, string path);
}
