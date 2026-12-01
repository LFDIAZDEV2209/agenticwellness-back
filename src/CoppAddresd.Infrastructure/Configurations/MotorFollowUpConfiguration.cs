using CoppAddresd.Domain.Wellness365;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoppAddresd.Infrastructure.Configurations;

internal sealed class MotorFollowUpConfiguration : IEntityTypeConfiguration<MotorFollowUp>
{
    public void Configure(EntityTypeBuilder<MotorFollowUp> builder)
    {
        builder.ToTable("motor_follow_up", "app");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.PersonId).HasColumnName("person_id");
        builder.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
        builder.Property(x => x.RequestId).HasColumnName("request_id");
        builder.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(16);
        builder.Property(x => x.Text).HasColumnName("text").HasMaxLength(2000);
        builder.Property(x => x.Channel).HasColumnName("channel").HasMaxLength(16);
        builder.Property(x => x.Outcome).HasColumnName("outcome").HasMaxLength(16);
        builder.Property(x => x.CreatedAt).HasColumnName("created_at");
        builder.HasOne<Motor365Person>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.PersonId, x.ActorUserId, x.RequestId }).IsUnique().HasDatabaseName("ux_motor_follow_up_request");
        builder.HasIndex(x => new { x.PersonId, x.CreatedAt, x.Id }).IsDescending(false, true, true);
    }
}
