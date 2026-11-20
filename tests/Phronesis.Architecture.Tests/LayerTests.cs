using System.Reflection;
using NetArchTest.Rules;

namespace Phronesis.Architecture.Tests;

/// <summary>Dependency rules from target architecture §4.1. A failure lists the offending types.</summary>
public class LayerTests
{
    private const string Shared = "Phronesis.Shared";
    private const string Domain = "Phronesis.Domain";
    private const string Application = "Phronesis.Application";
    private const string Infrastructure = "Phronesis.Infrastructure";
    private const string Api = "Phronesis.Api";

    private static Assembly Load(string name) => Assembly.Load(name);

    private static void ShouldPass(ConditionList rule)
    {
        var result = rule.GetResult();
        result.IsSuccessful.ShouldBeTrue(
            "Violations: " + string.Join(", ", result.FailingTypeNames ?? []));
    }

    [Fact]
    public void Shared_depends_on_nothing_in_the_solution() =>
        ShouldPass(Types.InAssembly(Load(Shared)).ShouldNot().HaveDependencyOnAny(Domain, Application, Infrastructure, Api));

    [Fact]
    public void Domain_depends_only_on_shared() =>
        ShouldPass(Types.InAssembly(Load(Domain)).ShouldNot()
            .HaveDependencyOnAny(Application, Infrastructure, Api, "Microsoft.EntityFrameworkCore", "Microsoft.AspNetCore"));

    [Fact]
    public void Application_does_not_depend_on_infrastructure_api_or_ef() =>
        ShouldPass(Types.InAssembly(Load(Application)).ShouldNot()
            .HaveDependencyOnAny(Infrastructure, Api, "Microsoft.EntityFrameworkCore", "Npgsql"));

    [Fact]
    public void Infrastructure_does_not_depend_on_api() =>
        ShouldPass(Types.InAssembly(Load(Infrastructure)).ShouldNot().HaveDependencyOn(Api));

    [Fact]
    public void Api_never_touches_the_database_directly() =>
        ShouldPass(Types.InAssembly(Load(Api)).ShouldNot()
            .HaveDependencyOnAny("Microsoft.EntityFrameworkCore", "Npgsql", Infrastructure + ".Persistence"));

    [Fact]
    public void Handlers_are_sealed_and_not_public_api()
    {
        var handlers = Types.InAssembly(Load(Application))
            .That().ImplementInterface(typeof(Phronesis.Application.Abstractions.ICommandHandler<,>))
            .Or().ImplementInterface(typeof(Phronesis.Application.Abstractions.IQueryHandler<,>));
        ShouldPass(handlers.Should().BeSealed().And().NotBePublic());
    }

    [Fact]
    public void Domain_events_are_immutable_records()
    {
        ShouldPass(Types.InAssembly(Load(Domain))
            .That().ImplementInterface(typeof(Phronesis.Domain.Common.IDomainEvent))
            .And().AreNotAbstract()
            .Should().BeImmutable());
    }
}
