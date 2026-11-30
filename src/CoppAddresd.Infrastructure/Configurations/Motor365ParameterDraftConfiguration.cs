using System.Text.Json;
using CoppAddresd.Domain.Wellness365;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoppAddresd.Infrastructure.Configurations;

public sealed class Motor365ParameterDraftConfiguration : IEntityTypeConfiguration<Motor365ParameterDraft>
{
    public void Configure(EntityTypeBuilder<Motor365ParameterDraft> builder)
    {
        builder.ToTable("motor365_parameter_drafts", "erp");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.ParametersJson).HasColumnType("jsonb");
        builder.Property(x => x.Area).HasMaxLength(24);
        builder.Property(x => x.ContentKind).HasMaxLength(24).HasDefaultValue("parameters");
        builder.Property(x => x.EngineVersion).HasMaxLength(32);
        builder.Property(x => x.Hash).HasMaxLength(64);
        builder.Property(x => x.Reason).HasMaxLength(500);
        builder.Property(x => x.ApprovalNotes).HasMaxLength(1000);
        builder.Property(x => x.RevocationReason).HasMaxLength(500);
        builder.HasIndex(x => x.PublishedVersion).IsUnique();
        builder.HasIndex(x => new { x.ContentKind, x.ContentVersion }).IsUnique();
        builder.HasIndex(x => new { x.CreatedAt, x.Id });
        builder.HasOne<Motor365EngineParams>().WithMany().HasForeignKey(x => x.PublishedVersion).OnDelete(DeleteBehavior.Restrict);
        foreach (var property in builder.Metadata.GetProperties())
            property.SetColumnName(JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name));
    }
}
