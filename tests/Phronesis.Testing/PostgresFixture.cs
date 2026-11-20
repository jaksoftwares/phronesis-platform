using Microsoft.EntityFrameworkCore;
using Npgsql;
using Phronesis.Infrastructure.Persistence;
using Respawn;
using Testcontainers.PostgreSql;
using Xunit;

namespace Phronesis.Testing;

/// <summary>
/// A real PostgreSQL 17 (same major version as production) in a throwaway container, shared by a test assembly.
/// The main database is migrated once; <see cref="ResetAsync"/> wipes data between tests without re-migrating.
/// Requires Docker.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public const string Image = "postgres:17-alpine";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(Image)
        .WithDatabase("phronesis")
        .WithUsername("phronesis")
        .WithPassword("phronesis-tests")
        .Build();

    private Respawner? _respawner;

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();

        await using (var db = CreateDbContext())
        {
            await db.Database.MigrateAsync();
        }

        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        _respawner = await Respawner.CreateAsync(connection, new RespawnerOptions
        {
            DbAdapter = DbAdapter.Postgres,
            SchemasToExclude = ["public", "jobs"],
        });
    }

    /// <summary>Deletes all rows in module schemas (migrations history and Hangfire are kept).</summary>
    public async Task ResetAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await _respawner!.ResetAsync(connection);
    }

    /// <summary>A plain context on the migrated database (no interceptors), for arranging and asserting.</summary>
    public PhronesisDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<PhronesisDbContext>();
        PersistenceSetup.Configure(options, ConnectionString);
        return new PhronesisDbContext(options.Options);
    }

    /// <summary>Creates an empty, separate database and returns its connection string.</summary>
    public async Task<string> CreateDatabaseAsync(string name)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
        await command.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(ConnectionString) { Database = name }.ConnectionString;
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}
