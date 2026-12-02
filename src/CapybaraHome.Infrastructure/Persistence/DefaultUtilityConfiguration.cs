using CapybaraHome.Domain.Homes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CapybaraHome.Infrastructure.Persistence;

/// <summary>Maps <see cref="DefaultUtility"/> to its table.</summary>
public class DefaultUtilityConfiguration : IEntityTypeConfiguration<DefaultUtility>
{
    /// <summary>Configures the default utility line mapping.</summary>
    public void Configure(EntityTypeBuilder<DefaultUtility> builder)
    {
        builder.Property(u => u.Kind).HasConversion<string>().HasMaxLength(20);
        builder.Property(u => u.Label).HasMaxLength(200);
        builder.Property(u => u.MonthlyCost).HasConversion<double>();
    }
}
