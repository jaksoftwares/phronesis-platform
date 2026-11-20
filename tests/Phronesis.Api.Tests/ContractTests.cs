using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Infrastructure;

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
    /// <c>UPDATE_OPENAPI=1</c> to refresh it after an intentional API change, and commit the diff.
    /// </summary>
    [Fact]
    public async Task OpenApi_document_matches_the_committed_contract()
    {
        var ct = TestContext.Current.CancellationToken;
        var json = await factory.CreateClient().GetStringAsync("/openapi/v1.json", ct);
        var actual = JsonNode.Parse(json)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).ReplaceLineEndings("\n") + "\n";

        var path = Path.Combine(RepositoryRoot(), "docs", "api", "openapi.v1.json");
        if (Environment.GetEnvironmentVariable("UPDATE_OPENAPI") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, actual, ct);
        }

        File.Exists(path).ShouldBeTrue("docs/api/openapi.v1.json is missing; run the tests with UPDATE_OPENAPI=1.");
        (await File.ReadAllTextAsync(path, ct)).ReplaceLineEndings("\n")
            .ShouldBe(actual, "The API contract changed. Run the tests with UPDATE_OPENAPI=1 and commit docs/api/openapi.v1.json.");
    }

    [Fact]
    public void Startup_fails_fast_without_a_signing_key()
    {
        using var broken = factory.WithWebHostBuilder(b => b.UseSetting("Auth:Jwt:SigningKey", ""));
        Should.Throw<Microsoft.Extensions.Options.OptionsValidationException>(() => broken.CreateClient());
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Phronesis.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root (Phronesis.slnx) not found.");
    }
}
