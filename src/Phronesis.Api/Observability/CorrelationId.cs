using System.Diagnostics;
using System.Text.RegularExpressions;
using Serilog.Context;

namespace Phronesis.Api.Observability;

/// <summary>
/// One ID per request, shared by the web app, API logs, audit entries, outbox messages and error responses.
/// The web app sends <c>X-Correlation-Id</c>; if it is missing or malformed the W3C trace ID is used.
/// The value becomes <see cref="HttpContext.TraceIdentifier"/> and is echoed in the response.
/// </summary>
internal sealed partial class CorrelationIdMiddleware(RequestDelegate next)
{
    public const string Header = "X-Correlation-Id";

    public async Task InvokeAsync(HttpContext context)
    {
        var incoming = context.Request.Headers[Header].ToString();
        var id = Valid().IsMatch(incoming)
            ? incoming
            : Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");

        context.TraceIdentifier = id;
        Activity.Current?.SetTag("correlation.id", id);
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[Header] = id;
            return Task.CompletedTask;
        });

        using (LogContext.PushProperty("CorrelationId", id))
        {
            await next(context);
        }
    }

    [GeneratedRegex("^[A-Za-z0-9-]{8,64}$")]
    private static partial Regex Valid();
}
