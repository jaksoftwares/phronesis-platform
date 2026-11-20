using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Phronesis.Infrastructure.Persistence.Seeding;

namespace Phronesis.Infrastructure.Tests.Persistence;

public sealed class SeedingTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "Phronesis.Api";

        public string ContentRootPath { get; set; } = ".";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Log : List<string>;

    private sealed class Roles(Log log) : ReferenceDataSeeder
    {
        public override int Order => 10;

        public override Task SeedAsync(CancellationToken cancellationToken) { log.Add("roles"); return Task.CompletedTask; }
    }

    private sealed class Permissions(Log log) : ReferenceDataSeeder
    {
        public override int Order => 20;

        public override Task SeedAsync(CancellationToken cancellationToken) { log.Add("permissions"); return Task.CompletedTask; }
    }

    private sealed class DemoLearners(Log log) : DemoDataSeeder
    {
        public override int Order => 100;

        public override Task SeedAsync(CancellationToken cancellationToken) { log.Add("demo"); return Task.CompletedTask; }
    }

    private static async Task<Log> RunIn(string environment)
    {
        var log = new Log();
        ISeeder[] seeders = [new DemoLearners(log), new Permissions(log), new Roles(log)];
        await new SeedRunner(seeders, new Env(environment), NullLogger<SeedRunner>.Instance).RunAsync(TestContext.Current.CancellationToken);
        return log;
    }

    [Fact]
    public async Task Reference_data_runs_everywhere_in_order() =>
        (await RunIn(Environments.Production)).ShouldBe(["roles", "permissions"]);

    [Theory]
    [InlineData("Development")]
    [InlineData("Staging")]
    public async Task Demo_data_runs_only_locally_and_on_staging(string environment) =>
        (await RunIn(environment)).ShouldBe(["roles", "permissions", "demo"]);
}
