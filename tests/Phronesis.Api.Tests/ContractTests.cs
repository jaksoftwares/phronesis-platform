using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Testing;

namespace Phronesis.Api.Tests;

/// <summary>Rules every real endpoint must satisfy, and the published API contract.</summary>
public sealed class ContractTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Every_endpoint_declares_an_explicit_resolvable_policy()
    {
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        var policies = factory.Services.GetRequiredService<IAuthorizationPolicyProvider>();
        endpoints.ShouldNotBeEmpty();

        var violations = new List<string>();
        foreach (var endpoint in endpoints)
        {
            var route = endpoint.RoutePattern.RawText ?? endpoint.DisplayName ?? "?";
            if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            {
                continue;
            }

            var named = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>()
                .Select(a => a.Policy).Where(p => !string.IsNullOrEmpty(p)).ToList();
            if (named.Count == 0)
            {
                violations.Add($"{route}: no policy (add RequirePermission(...), RequireAuthorization(Policies.Authenticated) or a reviewed AllowAnonymous)");
                continue;
            }

            foreach (var policy in named)
            {
                try
                {
                    await policies.GetPolicyAsync(policy!);
                }
                catch (InvalidOperationException ex)
                {
                    violations.Add($"{route}: {ex.Message}");
                }
            }
        }

        violations.ShouldBeEmpty();
    }

    /// <summary>
    /// The committed OpenAPI document is the contract the web client is generated from. Run with
    /// <c>UPDATE_SNAPSHOTS=1</c> to refresh it after an intentional API change, and commit the diff.
    /// </summary>
    [Fact]
    public async Task OpenApi_document_matches_the_committed_contract()
    {
        var ct = TestContext.Current.CancellationToken;
        var json = await factory.CreateClient().GetStringAsync("/openapi/v1.json", ct);
        var actual = JsonNode.Parse(json)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).ReplaceLineEndings("\n") + "\n";

        var committed = await Snapshots.CommittedAsync("docs/api/openapi.v1.json", actual, ct);
        committed.ShouldNotBeNull("docs/api/openapi.v1.json is missing; run the tests with UPDATE_SNAPSHOTS=1.");
        committed.ShouldBe(actual, "The API contract changed. Run the tests with UPDATE_SNAPSHOTS=1 and commit docs/api/openapi.v1.json.");
    }

    /// <summary>The permission matrix document is generated from the role and permission catalogues.</summary>
    [Fact]
    public async Task Permission_matrix_document_matches_the_catalogues()
    {
        var actual = Phronesis.Application.Authorization.PermissionMatrix.ToMarkdown();
        var committed = await Snapshots.CommittedAsync("docs/specs/permission-matrix.md", actual, TestContext.Current.CancellationToken);
        committed.ShouldNotBeNull("docs/specs/permission-matrix.md is missing; run the tests with UPDATE_SNAPSHOTS=1.");
        committed.ShouldBe(actual, "Roles or permissions changed. Run the tests with UPDATE_SNAPSHOTS=1 and commit docs/specs/permission-matrix.md.");
    }

    [Fact]
    public async Task Personal_data_inventory_matches_the_map_that_deletions_follow()
    {
        var actual = Phronesis.Infrastructure.Compliance.PersonalData.Inventory();
        var committed = await Snapshots.CommittedAsync("docs/specs/data-inventory.md", actual, TestContext.Current.CancellationToken);
        committed.ShouldBe(actual, "The personal-data map changed. Run the tests with UPDATE_SNAPSHOTS=1 and commit docs/specs/data-inventory.md.");
    }

    [Fact]
    public void Startup_fails_fast_without_a_signing_key()
    {
        using var broken = factory.WithWebHostBuilder(b => b.UseSetting("Auth:Jwt:SigningKey", ""));
        Should.Throw<Microsoft.Extensions.Options.OptionsValidationException>(() => broken.CreateClient());
    }
}
