using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace CoppAddresd.Application.Features.Chat;

/// <summary>Cuerpo del reporte que envía la app. La persona y el hilo nunca viajan aquí: salen del JWT.</summary>
public sealed record ChatReportRequestDto(
    string? ExecutionId,
    string Reason,
    string? Comment,
    string ReplyText,
    string Source
);

public sealed record ChatReportCreatedDto(Guid Id);

/// <summary>
/// Reporte de una respuesta de Vita. El <c>UserId</c> proviene del JWT en el
/// controller, nunca del body del cliente.
/// </summary>
public sealed record ReportChatReplyCommand(
    Guid UserId,
    string? ExecutionId,
    string Reason,
    string? Comment,
    string ReplyText,
    string Source
) : IRequest<ReportChatReplyResult>;

/// <summary><see cref="RateLimited"/> = la persona ya hizo demasiados reportes en la última hora.</summary>
public sealed record ReportChatReplyResult(Guid? Id, bool RateLimited);

public sealed class ReportChatReplyCommandValidator : AbstractValidator<ReportChatReplyCommand>
{
    public ReportChatReplyCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty().WithMessage("Usuario no identificado.");
        RuleFor(x => x.Reason)
            .Must(reason => ChatMessageReport.Reasons.Contains(reason))
            .WithMessage("Reason debe ser offensive, unsafe, inaccurate u other.");
        RuleFor(x => x.Source)
            .Must(source => ChatMessageReport.Sources.Contains(source))
            .WithMessage("Source debe ser text o voice.");
        RuleFor(x => x.ReplyText)
            .NotEmpty().WithMessage("ReplyText es requerido.")
            .Must(text => text.Trim().Length is >= 1 and <= ChatMessageReport.MaxReplyTextLength)
            .WithMessage($"ReplyText no debe superar {ChatMessageReport.MaxReplyTextLength} caracteres.");
        RuleFor(x => x.Comment)
            .MaximumLength(ChatMessageReport.MaxCommentLength)
            .WithMessage($"Comment no debe superar {ChatMessageReport.MaxCommentLength} caracteres.");
        RuleFor(x => x.ExecutionId)
            .MaximumLength(ChatMessageReport.MaxExecutionIdLength)
            .WithMessage($"ExecutionId no debe superar {ChatMessageReport.MaxExecutionIdLength} caracteres.");
    }
}

public sealed class ReportChatReplyCommandHandler(
    IChatReportRepository reports,
    TimeProvider clock,
    ILogger<ReportChatReplyCommandHandler> logger
) : IRequestHandler<ReportChatReplyCommand, ReportChatReplyResult>
{
    /// <summary>Tope por persona y hora: frena el abuso sin estorbar a quien reporta varias respuestas seguidas.</summary>
    public const int MaxReportsPerHour = 20;

    public async Task<ReportChatReplyResult> Handle(ReportChatReplyCommand request, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var executionId = string.IsNullOrWhiteSpace(request.ExecutionId) ? null : request.ExecutionId.Trim();

        // Reenviar el mismo reporte (reintento de red, doble toque) no cuenta ni duplica.
        if (executionId is not null
            && await reports.FindDuplicateAsync(request.UserId, executionId, request.Reason, ct) is { } existing)
        {
            return new ReportChatReplyResult(existing.Id, false);
        }

        if (await reports.CountSinceAsync(request.UserId, now.AddHours(-1), ct) >= MaxReportsPerHour)
        {
            logger.LogWarning("Reporte de respuesta de Vita rechazado por límite: userId={UserId}", request.UserId);
            return new ReportChatReplyResult(null, true);
        }

        var comment = string.IsNullOrWhiteSpace(request.Comment) ? null : request.Comment.Trim();
        var saved = await reports.AddAsync(new ChatMessageReport
        {
            Id = Guid.NewGuid(),
            UserId = request.UserId,
            ExecutionId = executionId,
            Reason = request.Reason,
            Source = request.Source,
            Comment = comment,
            ReplyText = request.ReplyText.Trim(),
            Status = "open",
            CreatedAt = now,
        }, ct);

        // Nunca se registra el texto ni el comentario: pueden contener datos de salud.
        logger.LogInformation(
            "Respuesta de Vita reportada: reportId={ReportId}, reason={Reason}, source={Source}",
            saved.Id, saved.Reason, saved.Source);
        return new ReportChatReplyResult(saved.Id, false);
    }
}
