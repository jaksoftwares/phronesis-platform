using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace Phronesis.Api.Tests.Infrastructure;

/// <summary>
/// Lets a test request say which address it comes from (the test server gives none), for rules that look at the
/// caller's address such as shared-link detection on store papers.
/// </summary>
internal sealed class TestClientAddress : IStartupFilter
{
    public const string Header = "X-Test-Client-Address";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (ctx, call) =>
        {
            if (ctx.Request.Headers.TryGetValue(Header, out var value) && IPAddress.TryParse(value.ToString(), out var address))
            {
                ctx.Connection.RemoteIpAddress = address;
            }

            await call();
        });
        next(app);
    };
}
