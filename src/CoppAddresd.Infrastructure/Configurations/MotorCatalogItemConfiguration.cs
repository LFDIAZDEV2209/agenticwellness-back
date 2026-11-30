using System.Text.Json;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Wellness365;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoppAddresd.Infrastructure.Configurations;

public sealed class MotorCatalogItemConfiguration : IEntityTypeConfiguration<MotorCatalogItem>
{
    public void Configure(EntityTypeBuilder<MotorCatalogItem> builder)
    {
        builder.ToTable("catalog_motor365_items", "app", table =>
        {
            table.HasCheckConstraint("ck_catalog_motor365_kind", "kind IN ('food-catalog', 'exercise-catalog')");
            table.HasCheckConstraint("ck_catalog_motor365_version", "version >= 1");
        });
        builder.HasKey(x => new { x.Kind, x.Code });
        builder.Property(x => x.Kind).HasMaxLength(24).UseCollation("C");
        builder.Property(x => x.Code).HasMaxLength(60).UseCollation("C");
        builder.Property(x => x.Version).IsConcurrencyToken();
        builder.Property(x => x.ContentJson).HasColumnType("jsonb");
        builder.HasOne<MediaItem>().WithMany().HasForeignKey(x => x.MediaId).OnDelete(DeleteBehavior.Restrict);
        foreach (var property in builder.Metadata.GetProperties())
            property.SetColumnName(JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name));
    }
}
