using CoppAddresd.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoppAddresd.Infrastructure.Configurations;

/// <summary>
/// Reportes de respuestas de Vita en el schema <c>app</c>. El FK hacia
/// auth.users se crea por SQL en la migración (fuera del modelo EF), como en
/// <c>device_tokens</c>: la tabla Users vive en el schema auth y la gestiona el
/// Auth Service.
/// </summary>
public sealed class ChatMessageReportConfiguration : IEntityTypeConfiguration<ChatMessageReport>
{
    public void Configure(EntityTypeBuilder<ChatMessageReport> builder)
    {
        builder.ToTable("chat_message_reports", "app", table =>
        {
            table.HasCheckConstraint("ck_chat_message_reports_reason",
                "reason IN ('offensive', 'unsafe', 'inaccurate', 'other')");
            table.HasCheckConstraint("ck_chat_message_reports_source", "source IN ('text', 'voice')");
            table.HasCheckConstraint("ck_chat_message_reports_status", "status IN ('open', 'reviewed', 'dismissed')");
            table.HasCheckConstraint("ck_chat_message_reports_reply_text",
                "char_length(reply_text) BETWEEN 1 AND 4000");
            table.HasCheckConstraint("ck_chat_message_reports_comment",
                "comment IS NULL OR char_length(comment) BETWEEN 1 AND 1000");
        });

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
        builder.Property(x => x.UserId).HasColumnName("user_id");
        builder.Property(x => x.ExecutionId).HasColumnName("execution_id")
            .HasMaxLength(ChatMessageReport.MaxExecutionIdLength);
        builder.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(16).IsRequired();
        builder.Property(x => x.Source).HasColumnName("source").HasMaxLength(8).IsRequired();
        builder.Property(x => x.Comment).HasColumnName("comment").HasMaxLength(ChatMessageReport.MaxCommentLength);
        builder.Property(x => x.ReplyText).HasColumnName("reply_text")
            .HasMaxLength(ChatMessageReport.MaxReplyTextLength).IsRequired();
        builder.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).HasDefaultValue("open").IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz")
            .HasDefaultValueSql("now()");

        // Límite por usuario/hora y listado reciente del equipo.
        builder.HasIndex(x => new { x.UserId, x.CreatedAt })
            .HasDatabaseName("ix_chat_message_reports_user_id_created_at");
        // Cola de revisión: lo abierto primero.
        builder.HasIndex(x => new { x.Status, x.CreatedAt })
            .HasDatabaseName("ix_chat_message_reports_status_created_at");
        // El mismo reporte (misma respuesta y motivo) de la misma persona no se duplica.
        builder.HasIndex(x => new { x.UserId, x.ExecutionId, x.Reason })
            .HasDatabaseName("ux_chat_message_reports_user_execution_reason")
            .HasFilter("execution_id IS NOT NULL")
            .IsUnique();
    }
}
