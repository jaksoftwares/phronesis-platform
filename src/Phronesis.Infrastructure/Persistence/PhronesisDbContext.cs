using Microsoft.EntityFrameworkCore;
using Phronesis.Domain.Common;
using Phronesis.Infrastructure.Persistence.Auditing;
using Phronesis.Infrastructure.Persistence.Outbox;

namespace Phronesis.Infrastructure.Persistence;

/// <summary>
/// The single database context. Module configurations live in <c>Configurations/&lt;Module&gt;/</c> and are
/// discovered automatically. Only Infrastructure sees this type (an architecture test enforces it).
/// </summary>
public sealed class PhronesisDbContext(DbContextOptions<PhronesisDbContext> options) : DbContext(options)
{
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(PhronesisDbContext).Assembly);

        // Trigram matching for library search that tolerates spelling mistakes (P5.5). A trusted extension:
        // the database owner can enable it without superuser rights.
        modelBuilder.HasPostgresExtension("pg_trgm");

        // Admission numbers: a sequence never hands out the same number twice, even across failed transactions.
        modelBuilder.HasSequence<long>(People.PeopleServices.AdmissionSequence, Schemas.People);
        modelBuilder.HasSequence<long>(Commerce.EfOrderRepository.InvoiceSequence, Schemas.Commerce).StartsAt(10001);
        modelBuilder.HasSequence<long>(Support.EfSupportTicketRepository.NumberSequence, Schemas.Support);
        modelBuilder.HasSequence<long>(Safeguarding.EfSafeguardingRepository.NumberSequence, Schemas.Safeguarding);

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            var clr = entityType.ClrType;
            if (typeof(Entity).IsAssignableFrom(clr))
            {
                // IDs are UUID v7 generated in the domain, never by the database.
                modelBuilder.Entity(clr).Property(nameof(Entity.Id)).ValueGeneratedNever();
            }

            if (typeof(AggregateRoot).IsAssignableFrom(clr))
            {
                modelBuilder.Entity(clr).Ignore(nameof(AggregateRoot.DomainEvents));
            }
        }
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);

        // Money and other decimals: numeric(19,4). Strings must state their length explicitly or use text.
        configurationBuilder.Properties<decimal>().HavePrecision(19, 4);
    }
}
