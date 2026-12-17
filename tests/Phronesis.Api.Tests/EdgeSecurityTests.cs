using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Phronesis.Api.Tests.Infrastructure;

namespace Phronesis.Api.Tests;

public sealed class EdgeSecurityTests(ApiWithTestEndpointsFactory factory) : IClassFixture<ApiWithTestEndpointsFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Correlation_id_is_echoed_and_used_as_the_problem_trace_id()
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/_test/conflict");
        request.Headers.Add("X-Correlation-Id", "web-7f3a9c21");

        var response = await client.SendAsync(request, Ct);

        response.Headers.GetValues("X-Correlation-Id").Single().ShouldBe("web-7f3a9c21");
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("traceId").GetString().ShouldBe("web-7f3a9c21");
    }

    [Fact]
    public async Task Malformed_correlation_ids_are_replaced()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        request.Headers.Add("X-Correlation-Id", "<script>");

        var response = await factory.CreateClient().SendAsync(request, Ct);

        response.Headers.GetValues("X-Correlation-Id").Single().ShouldMatch("^[0-9a-f]{32}$");
    }

    [Fact]
    public async Task Api_responses_carry_security_headers_and_no_server_header()
    {
        var response = await factory.CreateClient().GetAsync("/health/live", Ct);

        response.Headers.GetValues("X-Content-Type-Options").Single().ShouldBe("nosniff");
        response.Headers.GetValues("X-Frame-Options").Single().ShouldBe("DENY");
        response.Headers.GetValues("Referrer-Policy").Single().ShouldBe("no-referrer");
        response.Headers.GetValues("Content-Security-Policy").Single().ShouldBe("default-src 'none'; frame-ancestors 'none'");
        response.Headers.Contains("Server").ShouldBeFalse();
    }

    [Fact]
    public async Task Answers_are_not_stored_unless_an_endpoint_says_so()
    {
        var client = factory.CreateClient();

        (await client.GetAsync("/api/v1/plans", Ct)).Headers.CacheControl!.NoStore.ShouldBeTrue();
        (await client.GetAsync("/api/v1/organisation", Ct)).Headers.CacheControl!.Public.ShouldBeTrue();
    }

    [Theory]
    [InlineData(ApiFactory.WebOrigin, true)]
    [InlineData("https://evil.example", false)]
    public async Task Cors_allows_only_the_configured_web_origin(string origin, bool allowed)
    {
        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/v1/_test/me");
        preflight.Headers.Add("Origin", origin);
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        preflight.Headers.Add("Access-Control-Request-Headers", "authorization");

        var response = await factory.CreateClient().SendAsync(preflight, Ct);

        if (allowed)
        {
            response.Headers.GetValues("Access-Control-Allow-Origin").Single().ShouldBe(origin);
            response.Headers.GetValues("Access-Control-Allow-Credentials").Single().ShouldBe("true");
        }
        else
        {
            response.Headers.Contains("Access-Control-Allow-Origin").ShouldBeFalse();
        }
    }

    [Fact]
    public async Task Auth_endpoints_are_rate_limited_with_a_problem_response()
    {
        var client = factory.CreateClient();
        for (var i = 0; i < 10; i++)
        {
            (await client.PostAsync("/api/v1/_test/login-like", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        var limited = await client.PostAsync("/api/v1/_test/login-like", null, Ct);

        limited.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter.ShouldNotBeNull();
        (await limited.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().ShouldBe("common.rate_limited");
    }
}
