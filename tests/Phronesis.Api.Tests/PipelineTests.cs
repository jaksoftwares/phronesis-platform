using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Phronesis.Api.Tests.Infrastructure;

namespace Phronesis.Api.Tests;

public sealed class PipelineTests(ApiWithTestEndpointsFactory factory) : IClassFixture<ApiWithTestEndpointsFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<JsonElement> ProblemOf(HttpResponseMessage response)
    {
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    [Fact]
    public async Task Liveness_is_public()
    {
        var response = await factory.CreateClient().GetAsync("/health/live", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Readiness_checks_postgres_storage_and_jobs()
    {
        var response = await factory.CreateClient().GetAsync("/health/ready", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldBe("Healthy");
    }

    [Fact]
    public async Task Jobs_dashboard_requires_the_admin_jobs_permission()
    {
        (await factory.CreateClient().GetAsync("/admin/jobs", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await factory.CreateClientAs(Guid.CreateVersion7()).GetAsync("/admin/jobs", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await factory.CreateClientAs(Guid.CreateVersion7(), "admin.jobs").GetAsync("/admin/jobs", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Anonymous_caller_gets_401_problem()
    {
        var response = await factory.CreateClient().GetAsync("/api/v1/_test/me", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var problem = await ProblemOf(response);
        problem.GetProperty("code").GetString().ShouldBe("auth.unauthenticated");
        problem.GetProperty("traceId").GetString().ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task Current_user_comes_from_the_sub_claim()
    {
        var userId = Guid.CreateVersion7();
        var response = await factory.CreateClientAs(userId).GetAsync("/api/v1/_test/me", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<Guid>(Ct)).ShouldBe(userId);
    }

    [Fact]
    public async Task Permission_policy_denies_without_the_permission_and_allows_with_it()
    {
        var without = await factory.CreateClientAs(Guid.CreateVersion7()).GetAsync("/api/v1/_test/jobs", Ct);
        without.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ProblemOf(without)).GetProperty("code").GetString().ShouldBe("auth.forbidden");

        var with = await factory.CreateClientAs(Guid.CreateVersion7(), "admin.jobs").GetAsync("/api/v1/_test/jobs", Ct);
        with.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Endpoint_without_a_policy_still_requires_sign_in()
    {
        var response = await factory.CreateClient().GetAsync("/api/v1/_test/no-policy", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Unknown_permission_never_silently_allows_or_denies()
    {
        var response = await factory.CreateClientAs(Guid.CreateVersion7(), "does.not_exist")
            .GetAsync("/api/v1/_test/unknown-permission", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
    }

    [Fact]
    public async Task Unhandled_exception_is_a_generic_500_without_internal_details()
    {
        var response = await factory.CreateClient().GetAsync("/api/v1/_test/boom", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        var body = await response.Content.ReadAsStringAsync(Ct);
        body.ShouldNotContain("secret internal detail");
        JsonDocument.Parse(body).RootElement.GetProperty("code").GetString().ShouldBe("server.unexpected");
    }

    [Fact]
    public async Task Validation_failure_lists_field_errors()
    {
        var response = await factory.CreateClient().GetAsync("/api/v1/_test/invalid", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await ProblemOf(response);
        problem.GetProperty("code").GetString().ShouldBe("common.validation_failed");
        problem.GetProperty("errors").GetProperty("email")[0].GetString().ShouldBe("Email is required.");
    }

    [Fact]
    public async Task Business_errors_map_to_their_status_and_code()
    {
        var response = await factory.CreateClient().GetAsync("/api/v1/_test/conflict", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ProblemOf(response)).GetProperty("code").GetString().ShouldBe("samples.taken");
    }

    [Fact]
    public async Task Collections_use_the_data_meta_envelope()
    {
        var json = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/v1/_test/page", Ct);

        json.GetProperty("data").GetArrayLength().ShouldBe(2);
        var pagination = json.GetProperty("meta").GetProperty("pagination");
        pagination.GetProperty("totalItems").GetInt64().ShouldBe(5);
        pagination.GetProperty("totalPages").GetInt32().ShouldBe(3);
    }

    [Fact]
    public async Task Unknown_route_for_a_signed_in_user_is_a_404_problem()
    {
        var response = await factory.CreateClientAs(Guid.CreateVersion7()).GetAsync("/api/v1/nothing-here", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ProblemOf(response)).GetProperty("code").GetString().ShouldBe("common.not_found");
    }
}
