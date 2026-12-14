using CoppAddresd.Domain.Exceptions;
using MediatR;

namespace CoppAddresd.Application.Features.Agents.Vita;

/// <summary>Concilia un acuse perdido sin autorizar una nueva confirmación.</summary>
public sealed record FindVitaReceipt(Guid UserId, string ProposalId) : IRequest<VitaCaptureReceiptDto?>;

/// <summary>Retiene una ventana de lectura tras el vencimiento, nunca de escritura.</summary>
public sealed class FindVitaReceiptHandler(VitaPatientAccess access, IVitaCaptureProposalTokens tokens,
    IVitaCaptureStore store, TimeProvider clock) : IRequestHandler<FindVitaReceipt, VitaCaptureReceiptDto?>
{
    /// <summary>Revalida titular, canal, vigencia y consentimientos antes de leer.</summary>
    public async Task<VitaCaptureReceiptDto?> Handle(FindVitaReceipt request, CancellationToken ct)
    {
        var proposal = tokens.Unprotect(request.ProposalId);
        if (proposal.UserId != request.UserId || proposal.Channel is not ("vita_chat" or "vita_voice"))
            throw new ForbiddenException("VITA_CAPTURE_OWNER_MISMATCH");
        if (proposal.ExpiresAt <= clock.GetUtcNow().AddMinutes(-5))
            throw VitaCaptureRules.Invalid("token", "VITA_CAPTURE_EXPIRED");
        var patient = proposal.Channel == "vita_voice"
            ? await access.RequireChatAndVoiceAsync(request.UserId, ct)
            : await access.RequireAsync(request.UserId, "chat", ct);
        if (patient.Id != proposal.PatientId) throw new ForbiddenException("VITA_CAPTURE_OWNER_MISMATCH");
        if (proposal.Data.Estimated) await access.RequireAsync(request.UserId, "food", ct);
        return await store.FindReceiptAsync(proposal, ct);
    }
}
