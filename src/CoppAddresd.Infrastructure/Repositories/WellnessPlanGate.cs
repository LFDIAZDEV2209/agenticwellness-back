using CoppAddresd.Application.Features.Wellness365;
using CoppAddresd.Domain.Wellness365;
using CoppAddresd.Infrastructure.Persistence;
using CoppAddresd.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Infrastructure.Repositories;

public sealed class WellnessPlanGate(AppDbContext db, WellnessJourneyStore journey,
    Motor365LegacyPilot? pilot = null) : IWellnessPlanGate
{
    public async Task<WellnessBlock?> CheckAsync(Guid patientId, CancellationToken ct)
    {
        if (!await db.Motor365People.AsNoTracking().AnyAsync(p => p.PatientId == patientId, ct)) return null;
        var userId = await db.PatientProfiles.AsNoTracking()
            .Where(p => p.Id == patientId && p.DeletedAt == null).Select(p => p.UserId).SingleOrDefaultAsync(ct);
        var access = userId is { } user ? await journey.GetAccessAsync(user, ct) : null;
        if (access is { MembershipActive: true } && access.PatientId == patientId)
            return access.ConsentCurrent ? null : MissingConsents();

        // El piloto no sustituye una membresía pagada existente, incluida una vencida.
        if (access is null && userId is { } pilotUser && pilot is not null
            && await pilot.GetLegalLocaleAsync(pilotUser, patientId, ct) is { } locale)
            return await pilot.HasCurrentConsentsAsync(pilotUser, locale, ct) ? null : MissingConsents();

        return new("membership_inactive", new("No hay una membresía activa.", "There is no active membership."));
    }

    private static WellnessBlock MissingConsents() =>
        new("terms", new("Faltan los consentimientos vigentes.", "Current consents are missing."));
}
