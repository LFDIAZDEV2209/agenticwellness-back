using CoppAddresd.Domain.Wellness365;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoppAddresd.Infrastructure.Configurations;

internal sealed class MotorStaffExerciseConfiguration : IEntityTypeConfiguration<MotorStaffExerciseSession>
{
    public void Configure(EntityTypeBuilder<MotorStaffExerciseSession> builder)
    {
        builder.ToTable("motor_staff_exercise_session", "app", table =>
        {
            table.HasCheckConstraint("ck_staff_exercise_day", "day BETWEEN 1 AND 365");
            table.HasCheckConstraint("ck_staff_exercise_duration", "duration_minutes BETWEEN 1 AND 1440");
            table.HasCheckConstraint("ck_staff_exercise_revision", "revision > 0 AND plan_version > 0");
            table.HasCheckConstraint("ck_staff_exercise_reason", "(revision = 1 AND reason IS NULL) OR (revision > 1 AND NULLIF(btrim(reason), '') IS NOT NULL)");
            table.HasCheckConstraint("ck_staff_exercise_items", "cardinality(exercise_ids) BETWEEN 1 AND 60");
            table.HasCheckConstraint("ck_staff_exercise_symptoms", "symptoms <@ ARRAY['mareo','hambre','fatiga','insomnio','nauseas']::text[]");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.PersonId).HasColumnName("person_id");
        builder.Property(x => x.Day).HasColumnName("day");
        builder.Property(x => x.LocalDate).HasColumnName("local_date");
        builder.Property(x => x.Revision).HasColumnName("revision");
        builder.Property(x => x.PlanVersion).HasColumnName("plan_version");
        builder.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
        builder.Property(x => x.RequestId).HasColumnName("request_id");
        builder.Property(x => x.ExerciseIds).HasColumnName("exercise_ids").HasColumnType("text[]");
        builder.Property(x => x.DurationMinutes).HasColumnName("duration_minutes");
        builder.Property(x => x.Symptoms).HasColumnName("symptoms").HasColumnType("text[]");
        builder.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(500);
        builder.Property(x => x.CreatedAt).HasColumnName("created_at");
        builder.HasOne<Motor365Person>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.PersonId, x.Day, x.Revision }).IsUnique().IsDescending(false, false, true);
        builder.HasIndex(x => new { x.PersonId, x.ActorUserId, x.RequestId }).IsUnique();
        builder.HasIndex(x => new { x.PersonId, x.CreatedAt, x.Id }).IsDescending(false, true, true);
    }
}
