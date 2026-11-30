using CoppAddresd.Application.Features.Agents;

namespace CoppAddresd.Application.Interfaces;

public interface IAgentExecutionsAuditQueryService
{
    Task<AgentExecutionsAuditPageDto> ListAuditAsync(ListAgentExecutionsAuditQuery query, CancellationToken ct);
    Task<AgentExecutionAuditDto?> GetAuditAsync(Guid executionId, CancellationToken ct);
}
