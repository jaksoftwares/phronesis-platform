using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Api.Tests.Authorization;

/// <summary>
/// Role × endpoint → expected outcome, for every endpoint (plan P1.4.3; Phase 2 exit: 100 % coverage).
/// Callers are real accounts with real sessions and tokens issued as sign-in issues them, so the roles'
/// permissions come from the database exactly as in production. All modules are released for these tests
/// so feature gates never hide an authorization mistake.
/// </summary>
[Collection(nameof(SharedDatabase))]
public sealed class AuthorizationMatrixTests(ApiFactory factory) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<EndpointExpectation> Rows => [.. AuthorizationMatrix.Rows];

    public static TheoryData<EndpointExpectation, string> RowsByRole
    {
        get
        {
            var data = new TheoryData<EndpointExpectation, string>();
            foreach (var row in AuthorizationMatrix.Rows)
            {
                foreach (var role in Roles.All)
                {
                    data.Add(row, role.Key);
                }
            }

            return data;
        }
    }

    public async ValueTask InitializeAsync()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SeedRunner>().RunAsync(Ct);
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        await db.Database.ExecuteSqlRawAsync("UPDATE admin.feature_flags SET enabled = true", Ct);
        factory.Services.GetRequiredService<IFeatureFlags>().Invalidate();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public void Every_mapped_endpoint_has_exactly_one_row()
    {
        var mapped = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(e =>
            {
                var route = "/" + (e.RoutePattern.RawText ?? string.Empty).TrimStart('/');
                var methods = e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
                return methods is { Count: > 0 }
                    ? methods.Select(m => $"{m} {route}")
                    : [$"{AuthorizationMatrix.AnyMethod} {route}"];
            })
            .ToHashSet(StringComparer.Ordinal);

        var rows = AuthorizationMatrix.Rows.Select(r => r.Key).ToList();

        rows.ShouldBeUnique("A route appears in the matrix twice.");
        mapped.Except(rows).ShouldBeEmpty("These endpoints have no row in AuthorizationMatrix. Add one stating who may call them.");
        rows.Except(mapped).ShouldBeEmpty("These matrix rows match no endpoint any more. Remove or correct them.");
    }

    [Fact]
    public void Rows_only_name_roles_from_the_catalogue() =>
        AuthorizationMatrix.Rows.SelectMany(r => r.AllowedRoles).ShouldAllBe(r => Roles.Find(r.Key) == r);

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task Anonymous_visitors_reach_only_public_endpoints(EndpointExpectation row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var status = await Call(factory.CreateClient(), row);

        if (row.Audience == Audience.SessionCookie)
        {
            status.ShouldBe(row.WithoutCookie!.Value, row.Key);
        }
        else if (row.Audience == Audience.Public)
        {
            status.ShouldNotBeOneOf([HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden], row.Key);
        }
        else
        {
            status.ShouldBe(HttpStatusCode.Unauthorized, row.Key);
        }
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task Signed_in_people_without_a_role_reach_public_and_own_data_endpoints_only(EndpointExpectation row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var (client, _) = await factory.SignInAsAsync();
        var status = await Call(client, row);

        if (row.Audience == Audience.SessionCookie)
        {
            status.ShouldBe(row.WithoutCookie!.Value, row.Key);
        }
        else if (row.Audience is Audience.Public or Audience.SignedIn)
        {
            status.ShouldNotBeOneOf([HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden], row.Key);
        }
        else
        {
            status.ShouldBe(HttpStatusCode.Forbidden, row.Key);
        }
    }

    [Theory]
    [MemberData(nameof(RowsByRole))]
    public async Task Each_role_reaches_exactly_the_endpoints_it_is_meant_to(EndpointExpectation row, string roleKey)
    {
        ArgumentNullException.ThrowIfNull(row);
        var role = Roles.Find(roleKey)!;
        var (client, _) = await factory.SignInAsAsync(role);
        var status = await Call(client, row);

        if (row.Audience == Audience.SessionCookie)
        {
            status.ShouldBe(row.WithoutCookie!.Value, $"{role.Key} → {row.Key}");
            return;
        }

        var allowed = row.Audience is Audience.Public or Audience.SignedIn || row.AllowedRoles.Contains(role);
        if (allowed)
        {
            status.ShouldNotBeOneOf([HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden], $"{role.Key} → {row.Key}");
        }
        else
        {
            status.ShouldBe(HttpStatusCode.Forbidden, $"{role.Key} → {row.Key}");
        }
    }

    private static async Task<HttpStatusCode> Call(HttpClient client, EndpointExpectation row)
    {
        var method = row.Method == AuthorizationMatrix.AnyMethod ? HttpMethod.Get : new HttpMethod(row.Method);
        using var request = new HttpRequestMessage(method, row.Path);
        // As the web app's browser requests do; cookie endpoints refuse requests from anywhere else.
        request.Headers.Add("Origin", ApiFactory.WebOrigin);
        if (row.Body is AuthorizationMatrix.FormUpload)
        {
            // Upload endpoints accept only multipart forms; anything else is refused by routing before authorization.
            request.Content = new MultipartFormDataContent { { new StringContent("Other"), "type" } };
        }
        else if (row.Body is not null)
        {
            request.Content = JsonContent.Create(row.Body);
        }

        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }
}
