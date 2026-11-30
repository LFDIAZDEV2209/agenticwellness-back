using System.Security.Cryptography;
using System.Text;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Exceptions;

namespace CoppAddresd.Application.Features.Agents;

public sealed record AgentPromptPolicyViolation(string Code, string Field, string MessageEs, string MessageEn);

public sealed class AgentPromptPolicyException(IReadOnlyList<AgentPromptPolicyViolation> violations)
    : UnprocessableEntityException("La versión contiene instrucciones que incumplen la política de publicación.")
{
    public const string Code = "policy_violation";
    public IReadOnlyList<AgentPromptPolicyViolation> Violations { get; } = violations;
}

public interface IAgentPromptRejectionAudit
{
    Task RecordAsync(Guid agentTypeId, Guid versionId, string operation,
        IReadOnlyList<string> rules, IReadOnlyDictionary<string, string> promptHashes, CancellationToken ct);
}

/// <summary>Valida antes de cambiar el estado y registra el rechazo antes de responder.</summary>
public sealed class AgentPromptPublicationGate(IAgentPromptRejectionAudit audit)
{
    public async Task EnsureAllowedAsync(AgentTypeVersion version, string operation, CancellationToken ct)
    {
        var violations = await EvaluateAndAuditAsync(version, operation, ct);
        if (violations.Count > 0)
            throw new AgentPromptPolicyException(violations);
    }

    internal async Task<IReadOnlyList<AgentPromptPolicyViolation>> EvaluateAndAuditAsync(
        AgentTypeVersion version, string operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var violations = AgentPromptPolicy.Evaluate(version.Config, ct, out var prompts);
        if (violations.Count == 0)
            return violations;

        var hashes = prompts.ToDictionary(
            pair => pair.Key,
            pair => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(pair.Value))));
        var rules = violations.Select(violation => violation.Code).Distinct(StringComparer.Ordinal).ToArray();
        await audit.RecordAsync(version.AgentTypeId, version.Id, operation, rules, hashes, ct);
        return violations;
    }
}
