using CoppAddresd.Domain.Entities.Analytics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoppAddresd.Infrastructure.Configurations;

public sealed class PilotAnalyticsEventConfiguration : IEntityTypeConfiguration<PilotAnalyticsEvent>
{
    public void Configure(EntityTypeBuilder<PilotAnalyticsEvent> builder)
    {
        builder.ToTable("pilot_events", "analytics");
        builder.HasKey(x => new { x.Subject, x.EventId, x.OccurredAt });
        builder.Property(x => x.Subject).HasColumnName("subject").HasMaxLength(64);
        builder.Property(x => x.EventId).HasColumnName("event_id");
        builder.Property(x => x.OccurredAt).HasColumnName("occurred_at");
        builder.Property(x => x.Name).HasColumnName("event_name").HasMaxLength(32);
        builder.Property(x => x.Step).HasColumnName("step").HasMaxLength(16);
        builder.Property(x => x.MeasurementType).HasColumnName("measurement_type").HasMaxLength(16);
        builder.Property(x => x.Source).HasColumnName("source").HasMaxLength(16);
        builder.Property(x => x.Module).HasColumnName("module").HasMaxLength(16);
        builder.HasIndex(x => x.OccurredAt).HasDatabaseName("ix_pilot_events_occurred_at");
    }
}
