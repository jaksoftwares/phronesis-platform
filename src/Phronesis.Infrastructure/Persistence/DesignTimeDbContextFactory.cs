using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Phronesis.Infrastructure.Persistence;

/// <summary>
/// Used only by <c>dotnet ef migrations add</c>. Adding a migration needs no database;
/// applying one is done with the API's <c>migrate</c> command.
/// </summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<PhronesisDbContext>
{
    public PhronesisDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<PhronesisDbContext>();
        PersistenceSetup.Configure(options, "Host=localhost;Database=phronesis_design");
        return new PhronesisDbContext(options.Options);
    }
}
