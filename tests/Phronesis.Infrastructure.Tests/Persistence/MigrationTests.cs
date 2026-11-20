using Microsoft.EntityFrameworkCore;
using Phronesis.Testing;

[assembly: AssemblyFixture(typeof(PostgresFixture))]

namespace Phronesis.Infrastructure.Tests.Persistence;

public sealed class MigrationTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migrations_are_applied_and_match_the_model()
    {
        await using var db = postgres.CreateDbContext();

        (await db.Database.GetPendingMigrationsAsync(Ct)).ShouldBeEmpty();
        db.Database.HasPendingModelChanges().ShouldBeFalse(
            "The model changed without a migration. Run: dotnet ef migrations add <Name> --project src/Phronesis.Infrastructure --output-dir Persistence/Migrations");
    }

    [Fact]
    public async Task Tables_are_snake_case_in_module_schemas()
    {
        await using var db = postgres.CreateDbContext();

        var tables = await db.Database
            .SqlQuery<string>($"SELECT table_schema || '.' || table_name AS \"Value\" FROM information_schema.tables WHERE table_schema NOT IN ('pg_catalog', 'information_schema') ORDER BY 1")
            .ToListAsync(Ct);

        tables.ShouldContain("audit.entries");
        tables.ShouldContain("outbox.messages");
        tables.ShouldContain("public.__ef_migrations_history");
        tables.ShouldAllBe(t => t.All(c => !char.IsAsciiLetterUpper(c)));
    }

    [Fact]
    public async Task Money_columns_use_numeric_19_4()
    {
        await using var db = postgres.CreateDbContext();
        var decimals = db.Model.GetEntityTypes().SelectMany(e => e.GetProperties()).Where(p => p.ClrType == typeof(decimal));
        decimals.ShouldAllBe(p => p.GetPrecision() == 19 && p.GetScale() == 4);
    }
}
