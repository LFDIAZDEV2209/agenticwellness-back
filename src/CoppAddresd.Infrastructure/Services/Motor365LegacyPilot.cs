using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Exceptions;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CoppAddresd.Infrastructure.Services;

public sealed class Motor365LegacyPilotSettings
{
    public const string SectionName = "Motor365LegacyPilot";

    public bool Enabled { get; set; }
    public Motor365LegacyPilotGrant[] Grants { get; set; } = [];
}

public sealed class Motor365LegacyPilotGrant
{
    public Guid PatientId { get; set; }
    public Guid UserId { get; set; }
    public Guid EnrollmentId { get; set; }
    public string Locale { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class Motor365LegacyPilot(AppDbContext db, TimeProvider clock,
    IOptionsMonitor<Motor365LegacyPilotSettings> settings, IAccountLegalConsentService consents)
{
    public async Task<string?> GetLegalLocaleAsync(Guid userId, Guid? patientId, CancellationToken ct)
    {
        var config = settings.CurrentValue;
        if (!config.Enabled || userId == Guid.Empty) return null;

        var now = clock.GetUtcNow();
        var approved = config.Grants.Where(grant => grant.UserId == userId && grant.ExpiresAt > now).Take(2).ToArray();
        if (approved.Length != 1) return null;
        var entry = approved[0];
        if (entry.PatientId == Guid.Empty || entry.EnrollmentId == Guid.Empty || entry.Locale is not ("es" or "en")
            || (patientId.HasValue && entry.PatientId != patientId.Value)) return null;

        // El permiso coincide con la inscripción y el vínculo de cuenta actuales, no con el correo del perfil.
        var eligible = await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value"
            FROM app.program_enrollments e
            JOIN app.program_templates t ON t.id = e.template_id
            JOIN app.patient_profiles p ON p.id = e.patient_id
            JOIN auth."Users" u ON u."Id" = p.user_id
            WHERE e.id = {entry.EnrollmentId} AND e.patient_id = {entry.PatientId}
              AND e.status = 'Active' AND t.total_weeks = 83
              AND p.status = 'Activo' AND p.deleted_at IS NULL AND p.user_id = {userId}
              AND u."IsActive" AND u."DeletionRequestedAt" IS NULL AND u."PurgedAt" IS NULL
              AND u."EmailConfirmed" AND nullif(btrim(u."Email"), '') IS NOT NULL
              AND nullif(btrim(u."NormalizedEmail"), '') IS NOT NULL AND nullif(u."PasswordHash", '') IS NOT NULL
              AND EXISTS (
                  SELECT 1 FROM auth."UserApplications" g
                  JOIN auth."Applications" a ON a."Id" = g."ApplicationId"
                  WHERE g."UserId" = u."Id" AND a."Code" = 'app' AND a."IsActive" AND NOT g."IsSuspended"
              )
            """).AnyAsync(ct);
        return eligible ? entry.Locale : null;
    }

    public async Task<bool> HasCurrentConsentsAsync(Guid userId, string locale, CancellationToken ct)
    {
        try
        {
            var status = await consents.GetJourneyStatusAsync(userId, locale, ct);
            return status.EnforcementEnabled && status.Documents.Count == 2 && !status.AcceptanceRequired;
        }
        catch (AccountLegalConsentException error) when (error.StatusCode == 503)
        {
            return false;
        }
    }
}
