using CoppAddresd.Application.Interfaces;
using MediatR;

namespace CoppAddresd.Application.Features.Agents;

/// <summary>Metadatos permitidos para la auditoría de una ejecución.</summary>
public sealed record AgentExecutionAuditDto(
    Guid Id,
    string? AgentTypeId,
    Guid? VersionId,
    string? SubjectPseudonym,
    string Status,
    int? LatencyMs,
    int? TokensIn,
    int? TokensOut,
    DateTimeOffset CreatedAt,
    DateTimeOffset? EndedAt,
    int? FeedbackRating,
    double? BestEvaluation);

public sealed record AgentExecutionsAuditPageDto(
    int Total,
    int Limit,
    int Offset,
    IReadOnlyList<AgentExecutionAuditDto> Items);

public sealed class AgentExecutionAuditUnavailableException : Exception;

public sealed record ListAgentExecutionsAuditQuery(
    string? AgentTypeId,
    string? Status,
    DateTimeOffset? FromDate,
    DateTimeOffset? ToDate,
    int Limit,
    int Offset) : IRequest<AgentExecutionsAuditPageDto>;

public sealed class ListAgentExecutionsAuditQueryHandler(IAgentExecutionsAuditQueryService service)
    : IRequestHandler<ListAgentExecutionsAuditQuery, AgentExecutionsAuditPageDto>
{
    public Task<AgentExecutionsAuditPageDto> Handle(ListAgentExecutionsAuditQuery request, CancellationToken ct) =>
        service.ListAuditAsync(request, ct);
}

public sealed record GetAgentExecutionAuditQuery(Guid ExecutionId) : IRequest<AgentExecutionAuditDto?>;

public sealed class GetAgentExecutionAuditQueryHandler(IAgentExecutionsAuditQueryService service)
    : IRequestHandler<GetAgentExecutionAuditQuery, AgentExecutionAuditDto?>
{
    public Task<AgentExecutionAuditDto?> Handle(GetAgentExecutionAuditQuery request, CancellationToken ct) =>
        service.GetAuditAsync(request.ExecutionId, ct);
}
