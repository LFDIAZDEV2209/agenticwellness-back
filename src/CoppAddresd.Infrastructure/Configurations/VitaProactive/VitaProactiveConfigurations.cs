using System.Text.Json;
using CoppAddresd.Domain.Entities.VitaProactive;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoppAddresd.Infrastructure.Configurations.VitaProactive;

/// <summary>
/// <c>app.vita_proactive_preferences</c>: opt-in y presupuesto del paciente
/// para Vita proactiva, una fila por usuario (<c>auth.users</c> vive en el
/// Auth Service: sin FK entre schemas, igual que <c>patient_profiles.user_id</c>).
/// <c>channels</c> en jsonb y <c>muted_topics</c> en text[].
/// </summary>
public sealed class VitaProactivePreferenceConfiguration : IEntityTypeConfiguration<VitaProactivePreference>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public void Configure(EntityTypeBuilder<VitaProactivePreference> builder)
    {
        builder.ToTable("vita_proactive_preferences", "app", t =>
        {
            t.HasCheckConstraint("ck_vita_proactive_preferences_max_per_day", "max_per_day BETWEEN 0 AND 2");
            // Habilitado exige opt-in sellado: el consentimiento nunca se presume.
            t.HasCheckConstraint("ck_vita_proactive_preferences_consent",
                "NOT enabled OR (consented_at IS NOT NULL AND consent_version IS NOT NULL)");
        });

        builder.HasKey(x => x.UserId);
        builder.Property(x => x.UserId).HasColumnName("user_id").ValueGeneratedNever();
        builder.Property(x => x.Enabled).HasColumnName("enabled").HasDefaultValue(false);
        builder.Property(x => x.Channels).HasColumnName("channels").HasColumnType("jsonb")
            .HasConversion(
                v => JsonSerializer.Serialize(v, Json),
                v => JsonSerializer.Deserialize<VitaProactiveChannels>(v, Json) ?? new VitaProactiveChannels())
            .HasDefaultValueSql("'{\"push\":false,\"chat\":false,\"whatsapp\":false,\"voice\":false}'::jsonb")
            .IsRequired()
            .Metadata.SetValueComparer(new ValueComparer<VitaProactiveChannels>(
                (a, b) => a != null && b != null && a.Push == b.Push && a.Chat == b.Chat
                    && a.Whatsapp == b.Whatsapp && a.Voice == b.Voice,
                a => HashCode.Combine(a.Push, a.Chat, a.Whatsapp, a.Voice),
                a => new VitaProactiveChannels { Push = a.Push, Chat = a.Chat, Whatsapp = a.Whatsapp, Voice = a.Voice }));
        builder.Property(x => x.MaxPerDay).HasColumnName("max_per_day").HasDefaultValue((short)2);
        builder.Property(x => x.QuietStart).HasColumnName("quiet_start").HasColumnType("time")
            .HasDefaultValueSql("'21:30'::time");
        builder.Property(x => x.QuietEnd).HasColumnName("quiet_end").HasColumnType("time")
            .HasDefaultValueSql("'08:00'::time");
        builder.Property(x => x.QuietModeUntil).HasColumnName("quiet_mode_until").HasColumnType("timestamptz");
        builder.Property(x => x.MutedTopics).HasColumnName("muted_topics").HasColumnType("text[]")
            .HasDefaultValueSql("'{}'::text[]")
            .Metadata.SetValueComparer(new ValueComparer<List<string>>(
                (a, b) => a != null && b != null && a.SequenceEqual(b),
                a => a.Aggregate(0, (hash, value) => HashCode.Combine(hash, value.GetHashCode())),
                a => a.ToList()));
        builder.Property(x => x.ConsentVersion).HasColumnName("consent_version").HasMaxLength(40);
        builder.Property(x => x.ConsentedAt).HasColumnName("consented_at").HasColumnType("timestamptz");
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamptz")
            .HasDefaultValueSql("now()");

        // Índice de candidatos del job: solo filas con opt-in activo (parcial, pequeño).
        builder.HasIndex(x => x.UserId, "ix_vita_proactive_preferences_enabled")
            .HasFilter("enabled AND consented_at IS NOT NULL");
    }
}

/// <summary>
/// <c>app.vita_proactive_events</c>: rastro auditable (AWA-170). Índices:
/// único parcial <c>(user_id, topic, local_date)</c> sobre eventos vivos
/// (queued/evaluating/sent) = dedup diario y reclamación segura entre
/// instancias; <c>(user_id, created_at)</c> para presupuesto e historial;
/// parcial de cola; <c>created_at</c> para la purga de retención (180 días).
/// </summary>
public sealed class VitaProactiveEventConfiguration : IEntityTypeConfiguration<VitaProactiveEvent>
{
    public void Configure(EntityTypeBuilder<VitaProactiveEvent> builder)
    {
        builder.ToTable("vita_proactive_events", "app", t =>
        {
            t.HasCheckConstraint("ck_vita_proactive_events_trigger",
                "trigger IN ('plan_idle','streak_risk','measure_due','checkin_wrap','welcome_back')");
            t.HasCheckConstraint("ck_vita_proactive_events_decision",
                "decision IN ('queued','evaluating','sent','blocked','suppressed','failed')");
            t.HasCheckConstraint("ck_vita_proactive_events_channel", "channel IS NULL OR channel IN ('push','chat')");
            t.HasCheckConstraint("ck_vita_proactive_events_feedback",
                "feedback IS NULL OR feedback IN ('opened','replied','dismissed','mute_topic')");
        });

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.UserId).HasColumnName("user_id");
        builder.Property(x => x.PatientId).HasColumnName("patient_id");
        builder.Property(x => x.Trigger).HasColumnName("trigger").HasMaxLength(32).IsRequired();
        builder.Property(x => x.Topic).HasColumnName("topic").HasMaxLength(32).IsRequired();
        builder.Property(x => x.LocalDate).HasColumnName("local_date").HasColumnType("date");
        builder.Property(x => x.Channel).HasColumnName("channel").HasMaxLength(16);
        builder.Property(x => x.Decision).HasColumnName("decision").HasMaxLength(16).IsRequired();
        builder.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(64);
        builder.Property(x => x.DataRefs).HasColumnName("data_refs").HasColumnType("jsonb");
        builder.Property(x => x.MessageId).HasColumnName("message_id").HasMaxLength(128);
        builder.Property(x => x.TemplateVersion).HasColumnName("template_version").HasMaxLength(32);
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz")
            .HasDefaultValueSql("now()");
        builder.Property(x => x.OpenedAt).HasColumnName("opened_at").HasColumnType("timestamptz");
        builder.Property(x => x.RepliedAt).HasColumnName("replied_at").HasColumnType("timestamptz");
        builder.Property(x => x.ActionAt).HasColumnName("action_at").HasColumnType("timestamptz");
        builder.Property(x => x.Feedback).HasColumnName("feedback").HasMaxLength(16);

        builder.HasIndex(x => new { x.UserId, x.Topic, x.LocalDate })
            .IsUnique()
            .HasDatabaseName("ux_vita_proactive_events_user_topic_day_live")
            .HasFilter("decision IN ('queued','evaluating','sent')");
        builder.HasIndex(x => new { x.UserId, x.CreatedAt })
            .HasDatabaseName("ix_vita_proactive_events_user_created_at");
        builder.HasIndex(x => x.CreatedAt, "ix_vita_proactive_events_queued")
            .HasFilter("decision = 'queued'");
        builder.HasIndex(x => x.CreatedAt, "ix_vita_proactive_events_created_at");

        builder.HasOne<CoppAddresd.Domain.Entities.PatientProfile>()
            .WithMany()
            .HasForeignKey(x => x.PatientId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
