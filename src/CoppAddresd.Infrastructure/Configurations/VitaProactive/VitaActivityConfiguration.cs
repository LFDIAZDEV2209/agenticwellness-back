using CoppAddresd.Domain.Entities.VitaProactive;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoppAddresd.Infrastructure.Configurations.VitaProactive;

public sealed class VitaActivityConfiguration : IEntityTypeConfiguration<VitaActivity>
{
    public void Configure(EntityTypeBuilder<VitaActivity> b)
    {
        b.ToTable("vita_activities", "app");
        b.HasKey(x => new { x.UserId, x.ActivityId });
        b.Property(x => x.UserId).HasColumnName("user_id");
        b.Property(x => x.ActivityId).HasColumnName("activity_id").HasMaxLength(128);
        b.Property(x => x.ProtectedToken).HasColumnName("protected_token");
        b.Property(x => x.ExpiresAt).HasColumnName("expires_at");
        b.HasIndex(x => x.ExpiresAt);
    }
}
