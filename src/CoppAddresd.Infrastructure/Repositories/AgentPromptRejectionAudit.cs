using System.Text.Json;
using CoppAddresd.Application.Features.Agents;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Enums;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Infrastructure.Repositories;

public sealed class AgentPromptRejectionAudit(AppDbContext db, IAuditActorContext actor) : IAgentPromptRejectionAudit
{
    public async Task RecordAsync(Guid agentTypeId, Guid versionId, string operation,
        IReadOnlyList<string> rules, IReadOnlyDictionary<string, string> promptHashes, CancellationToken ct)
    {
        var metadata = JsonSerializer.Serialize(new { agentTypeId, operation, rules, promptHashes });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO audit.activity_logs
                (action, schema_name, table_name, record_id, actor_type, user_id, request_id, correlation_id, metadata)
            VALUES ({nameof(AuditAction.AgentPromptPolicyRejected)}, 'agents', 'agent_type_versions',
                {versionId.ToString()}, {actor.ActorType.ToString().ToUpperInvariant()}, {actor.UserId},
                {actor.RequestId}, {actor.CorrelationId}, {metadata}::jsonb)
            """, ct);
    }
}
