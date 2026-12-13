using CoppAddresd.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoppAddresd.Infrastructure.Configurations;

public sealed partial class MedicationControlConfiguration :
    IEntityTypeConfiguration<MedicationPrnRegimen>, IEntityTypeConfiguration<MedicationPrnIntake>
{
    public void Configure(EntityTypeBuilder<MedicationPrnRegimen> b)
    {
        Common(b, "medication_prn_regimens");
        b.HasOne<PatientProfile>().WithMany().HasForeignKey(x => x.PatientId).OnDelete(DeleteBehavior.Restrict);
        b.Property(x => x.Name).HasMaxLength(150);
        b.Property(x => x.Unit).HasMaxLength(40);
        b.Property(x => x.TimeZone).HasMaxLength(100);
        b.Property(x => x.Reason).HasMaxLength(200);
        b.HasIndex(x => new { x.PatientId, x.Name });
        b.ToTable("medication_prn_regimens", "app", t => t.HasCheckConstraint("ck_prn_limits",
            "dosage > 0 AND min_interval_minutes > 0 AND max_per_day > 0 AND (end_date IS NULL OR end_date >= start_date)"));
    }

    public void Configure(EntityTypeBuilder<MedicationPrnIntake> b)
    {
        Common(b, "medication_prn_intakes");
        b.Property(x => x.Reason).HasMaxLength(200);
        b.Property(x => x.Channel).HasMaxLength(32);
        b.HasOne<MedicationPrnRegimen>().WithMany().HasPrincipalKey(x => new { x.PatientId, x.Id })
            .HasForeignKey(x => new { x.PatientId, x.RegimenId }).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.PatientId, x.RegimenId, x.OccurredAt }).IsUnique();
        b.HasIndex(x => new { x.PatientId, x.RegimenId, x.LocalDate });
    }
}
