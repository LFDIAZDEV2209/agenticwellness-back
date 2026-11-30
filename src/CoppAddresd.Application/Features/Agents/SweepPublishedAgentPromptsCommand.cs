using CoppAddresd.Application.Interfaces;
using MediatR;

namespace CoppAddresd.Application.Features.Agents;

public sealed record SweepPublishedAgentPromptsCommand(Guid? AfterVersionId)
    : IRequest<SweepPublishedAgentPromptsResult>;

public sealed record PublishedAgentPromptFinding(
    Guid AgentTypeId, Guid VersionId, IReadOnlyList<AgentPromptPolicyViolation> Rules);

public sealed record SweepPublishedAgentPromptsResult(
    int Scanned, IReadOnlyList<PublishedAgentPromptFinding> Findings, Guid? NextCursor);

public sealed class SweepPublishedAgentPromptsCommandHandler(
    IAgentCatalogRepository repository,
    AgentPromptPublicationGate gate) : IRequestHandler<SweepPublishedAgentPromptsCommand, SweepPublishedAgentPromptsResult>
{
    private const int BatchSize = 100;

    public async Task<SweepPublishedAgentPromptsResult> Handle(SweepPublishedAgentPromptsCommand request, CancellationToken ct)
    {
        var versions = await repository.ListPublishedVersionsAsync(request.AfterVersionId, BatchSize + 1, ct);
        var scanned = Math.Min(versions.Count, BatchSize);
        List<PublishedAgentPromptFinding> findings = [];
        foreach (var version in versions.Take(scanned))
        {
            var rules = await gate.EvaluateAndAuditAsync(version, "sweep_published_prompt", ct);
            if (rules.Count > 0)
                findings.Add(new(version.AgentTypeId, version.Id, rules));
        }

        return new(scanned, findings, versions.Count > BatchSize ? versions[BatchSize - 1].Id : null);
    }
}
