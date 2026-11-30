using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Entities.WellnessAssessments;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoppAddresd.Infrastructure.Configurations;

internal sealed class AssessmentCatalogConfiguration : IEntityTypeConfiguration<AssessmentCatalog>
{
    public void Configure(EntityTypeBuilder<AssessmentCatalog> builder)
    {
        builder.ToTable("catalogs", "wellness_assessment");
        builder.HasKey(x => x.Version);
        builder.Property(x => x.Version).HasColumnName("version").ValueGeneratedNever();
    }
}

internal sealed class AssessmentBatteryConfiguration : IEntityTypeConfiguration<AssessmentBattery>
{
    public void Configure(EntityTypeBuilder<AssessmentBattery> builder)
    {
        builder.ToTable("batteries", "wellness_assessment");
        builder.HasKey(x => new { x.Version, x.Id });
        builder.Property(x => x.Version).HasColumnName("version");
        builder.Property(x => x.Id).HasColumnName("id").HasMaxLength(64);
        builder.Property(x => x.Position).HasColumnName("position");
        builder.Property(x => x.TitleEs).HasColumnName("title_es").HasMaxLength(100);
        builder.Property(x => x.TitleEn).HasColumnName("title_en").HasMaxLength(100);
        builder.HasOne<AssessmentCatalog>().WithMany().HasForeignKey(x => x.Version);
        builder.HasIndex(x => new { x.Version, x.Position }).IsUnique().HasDatabaseName("ux_assessment_batteries_position");
    }
}

internal sealed class AssessmentQuestionConfiguration : IEntityTypeConfiguration<AssessmentQuestion>
{
    public void Configure(EntityTypeBuilder<AssessmentQuestion> builder)
    {
        builder.ToTable("questions", "wellness_assessment", table =>
        {
            table.HasCheckConstraint("ck_assessment_questions_kind", "kind IN ('text', 'yes_no')");
            table.HasCheckConstraint("ck_assessment_questions_screening", "screening_key IS NULL OR kind = 'yes_no'");
        });
        builder.HasKey(x => new { x.Version, x.Id });
        builder.Property(x => x.Version).HasColumnName("version");
        builder.Property(x => x.Id).HasColumnName("id").HasMaxLength(64);
        builder.Property(x => x.BatteryId).HasColumnName("battery_id").HasMaxLength(64);
        builder.Property(x => x.Position).HasColumnName("position");
        builder.Property(x => x.TextEs).HasColumnName("text_es").HasMaxLength(500);
        builder.Property(x => x.TextEn).HasColumnName("text_en").HasMaxLength(500);
        builder.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(16);
        builder.Property(x => x.ScreeningKey).HasColumnName("screening_key").HasMaxLength(64);
        builder.HasOne<AssessmentBattery>().WithMany().HasForeignKey(x => new { x.Version, x.BatteryId });
        builder.HasIndex(x => new { x.Version, x.BatteryId, x.Position }).IsUnique().HasDatabaseName("ux_assessment_questions_position");
        builder.HasIndex(x => new { x.Version, x.ScreeningKey }).IsUnique().HasDatabaseName("ux_assessment_questions_screening");
    }
}

internal sealed class AssessmentAnswerConfiguration : IEntityTypeConfiguration<AssessmentAnswer>
{
    public void Configure(EntityTypeBuilder<AssessmentAnswer> builder)
    {
        builder.ToTable("answers", "wellness_assessment", table =>
        {
            table.HasCheckConstraint("ck_assessment_answers_channel", "channel IN ('manual', 'ia')");
            table.HasCheckConstraint("ck_assessment_answers_revision", "revision > 0");
        });
        builder.HasKey(x => new { x.PatientId, x.OperationId });
        builder.Property(x => x.PatientId).HasColumnName("patient_id");
        builder.Property(x => x.OperationId).HasColumnName("operation_id");
        builder.Property(x => x.Version).HasColumnName("version");
        builder.Property(x => x.QuestionId).HasColumnName("question_id").HasMaxLength(64);
        builder.Property(x => x.Revision).HasColumnName("revision");
        builder.Property(x => x.Value).HasColumnName("value").HasMaxLength(500);
        builder.Property(x => x.Channel).HasColumnName("channel").HasMaxLength(8);
        builder.Property(x => x.AnsweredAt).HasColumnName("answered_at");
        builder.HasOne<PatientProfile>().WithMany().HasForeignKey(x => x.PatientId);
        builder.HasOne<AssessmentQuestion>().WithMany().HasForeignKey(x => new { x.Version, x.QuestionId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.PatientId, x.Version, x.QuestionId, x.Revision }).IsUnique()
            .HasDatabaseName("ux_assessment_answers_revision");
    }
}

internal sealed class AssessmentPauseConfiguration : IEntityTypeConfiguration<AssessmentPause>
{
    public void Configure(EntityTypeBuilder<AssessmentPause> builder)
    {
        builder.ToTable("pauses", "wellness_assessment");
        builder.HasKey(x => new { x.PatientId, x.Version });
        builder.Property(x => x.PatientId).HasColumnName("patient_id");
        builder.Property(x => x.Version).HasColumnName("version");
        builder.Property(x => x.IsPaused).HasColumnName("is_paused");
        builder.HasOne<PatientProfile>().WithMany().HasForeignKey(x => x.PatientId);
        builder.HasOne<AssessmentCatalog>().WithMany().HasForeignKey(x => x.Version).OnDelete(DeleteBehavior.Restrict);
    }
}
