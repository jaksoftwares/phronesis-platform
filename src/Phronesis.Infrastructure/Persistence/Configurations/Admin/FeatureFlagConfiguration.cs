using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Phronesis.Domain.Admin;

namespace Phronesis.Infrastructure.Persistence.Configurations.Admin;

internal sealed class FeatureFlagConfiguration : IEntityTypeConfiguration<FeatureFlag>
{
    public void Configure(EntityTypeBuilder<FeatureFlag> builder)
    {
        builder.ToTable("feature_flags", Schemas.Admin);
        builder.HasKey(f => f.Id);
        builder.Property(f => f.Key).HasMaxLength(50);
        builder.HasIndex(f => f.Key).IsUnique();
    }
}
