using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Constants;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CoppAddresd.Auth.Services;

public sealed record PaidSetupDocument(string Code, string Title, string Content, Guid VersionId);
public sealed record PaidSetupView(Guid PaymentId, string Status, string Email,
    IReadOnlyList<PaidSetupDocument>? Documents = null, string? AppUrl = null);
public sealed record PaidSignupDetails(
    string FirstName, string LastName, string EmergencyName, string EmergencyPhone,
    string Password, IReadOnlyList<Guid> VersionIds);
public sealed record PaidSignupResult(PaidSetupView? View, string? ErrorCode = null);

public sealed partial class PaidActivationSignupService(
    AuthDbContext db,
    UserManager<ApplicationUser> users,
    PaidActivationDemoSettings settings,
    PaidActivationLinks links)
{
    public Task<PaidSetupView?> GetAsync(PaidSetupProof proof, CancellationToken ct) =>
        GetCoreAsync(proof, forApp: false, deferConsent: false, ct);

    public Task<PaidSetupView?> GetAppSetupAsync(PaidSetupProof proof, CancellationToken ct) =>
        GetCoreAsync(proof, forApp: true, deferConsent: false, ct);

    public Task<PaidSetupView?> GetAppAccountSetupAsync(PaidSetupProof proof, CancellationToken ct) =>
        GetCoreAsync(proof, forApp: true, deferConsent: true, ct);

    private async Task<PaidSetupView?> GetCoreAsync(PaidSetupProof proof, bool forApp, bool deferConsent, CancellationToken ct)
    {
        var activation = await db.PaidActivations.AsNoTracking()
            .SingleOrDefaultAsync(row => row.PaymentId == proof.PaymentId, ct);
        if (activation is null || !PaidMembershipDemoService.IsActive(activation, DateTime.UtcNow)
            || !settings.AllowsRecipient(activation.Email) || !proof.Matches(activation))
            return null;
        if (proof.VerifyEmailFor is { } owner)
            return forApp && !proof.FromCheckout && activation.RedeemedAt is not null && activation.LinkedUserId == owner
                && await PaidActivationService.CanPrepareLinkedEmailAsync(db, users, activation, owner, ct)
                ? new(activation.PaymentId, "sign_in_required", activation.Email) : null;
        if (!forApp && activation.RedeemedAt is null)
            return new(activation.PaymentId, "welcome", activation.Email);
        if (activation.RedeemedAt is not null)
        {
            if (forApp || !proof.OwnsRedeemedSession(activation))
                return null;
            if (activation.LinkedUserId is not null)
                return Linked(activation);
        }
        var normalized = users.NormalizeEmail(activation.Email);
        if (await db.Users.AsNoTracking().AnyAsync(user => user.NormalizedEmail == normalized, ct))
            return new(activation.PaymentId, "sign_in_required", activation.Email);
        if (deferConsent)
            return new(activation.PaymentId, "account_setup_required", activation.Email);
        var codes = settings.LegalDocumentsFor(activation.Language);
        IReadOnlyList<PaidSetupDocument> documents = codes is null
            ? [] : await ReadDocumentsAsync(codes, lockPublication: false, ct);
        return new(activation.PaymentId, "setup_required", activation.Email, documents);
    }

    public Task<PaidSignupResult> CompleteAsync(
        PaidSetupProof proof, PaidSignupDetails request, string? ip, string userAgent, CancellationToken ct) =>
        CompleteCoreAsync(proof, request, ip, userAgent, forApp: false, deferConsent: false, ct);

    public Task<PaidSignupResult> CompleteAppAsync(
        PaidSetupProof proof, PaidSignupDetails request, string? ip, string userAgent, CancellationToken ct) =>
        CompleteCoreAsync(proof, request, ip, userAgent, forApp: true, deferConsent: false, ct);

    public Task<PaidSignupResult> CompleteAppAccountAsync(PaidSetupProof proof, string firstName, string lastName,
        string password, CancellationToken ct) =>
        CompleteCoreAsync(proof, new(firstName, lastName, "", "", password, []), null, "",
            forApp: true, deferConsent: true, ct);

    public Task<PaidSignupResult> CompleteManualAccountAsync(Guid paymentId, string email, string code,
        string firstName, string lastName, string password, CancellationToken ct) =>
        CompleteCoreAsync(null, new(firstName, lastName, "", "", password, []), null, "",
            forApp: true, deferConsent: true, ct, new ManualProof(paymentId, email, code));

    private sealed record ManualProof(Guid PaymentId, string Email, string Code);

    private async Task<PaidSignupResult> CompleteCoreAsync(
        PaidSetupProof? proof, PaidSignupDetails request, string? ip, string userAgent,
        bool forApp, bool deferConsent, CancellationToken ct, ManualProof? manual = null)
    {
        if (proof?.VerifyEmailFor is not null)
            return new(null, "invalid_activation_link");

        var firstName = request.FirstName.Trim();
        var lastName = request.LastName.Trim();
        var emergencyName = request.EmergencyName.Trim();
        var emergencyPhone = request.EmergencyPhone.Trim().Replace(" ", "", StringComparison.Ordinal);
        if (firstName.Length == 0 || lastName.Length == 0
            || (!deferConsent && (emergencyName.Length == 0 || !LocalPhone().IsMatch(emergencyPhone))))
            return new(null, "invalid_contact_details");

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var paymentId = manual?.PaymentId ?? proof!.PaymentId;
        var activation = await db.PaidActivations
            .FromSqlInterpolated($"""SELECT * FROM auth."PaidActivations" WHERE "PaymentId" = {paymentId} FOR UPDATE""")
            .SingleOrDefaultAsync(ct);
        if (activation is null || !PaidMembershipDemoService.IsActive(activation, DateTime.UtcNow)
            || !settings.AllowsRecipient(activation.Email))
            return new(null, manual is null ? "invalid_activation_link" : "activation_paid_membership_not_found");
        // En la app, abrir o verificar el enlace no lo canjea. Solo se consume
        // junto con el alta. Un reintento del mismo ticket ya canjeado puede continuar.
        var unredeemedAppLink = forApp && activation.RedeemedAt is null && proof?.Matches(activation) == true;
        if (manual is not null)
        {
            if (!string.Equals(users.NormalizeEmail(activation.Email), users.NormalizeEmail(manual.Email), StringComparison.Ordinal))
                return new(null, "invalid_activation_code");
            if (activation.LinkedUserId is not null)
                return new(null, "sign_in_required");
            if (!links.MatchesActivationCode(activation, manual.Code, DateTime.UtcNow))
                return new(null, "invalid_activation_code");
        }
        else
        {
            if (forApp && proof?.OwnsCompletedCheckout(activation) == true)
                return new(Linked(activation));
            if (!unredeemedAppLink && proof?.OwnsRedeemedSession(activation) != true)
                return new(null, "invalid_activation_link");
            if (activation.LinkedUserId is not null)
                return new(Linked(activation));
        }

        PaidAccountLegalDocumentCodes? codes = null;
        IReadOnlyList<PaidSetupDocument> documents = [];
        if (!deferConsent)
        {
            codes = settings.LegalDocumentsFor(activation.Language);
            if (codes is null)
                return new(null, "consent_unavailable");
            documents = await ReadDocumentsAsync(codes, lockPublication: true, ct);
            if (documents.Count != 2 || documents.Any(document => string.IsNullOrWhiteSpace(document.Content)))
                return new(null, "consent_unavailable");
            if (request.VersionIds.Count != 2 || !request.VersionIds.ToHashSet()
                    .SetEquals(documents.Select(document => document.VersionId)))
                return new(null, "document_version_changed");
        }

        var normalizedEmail = users.NormalizeEmail(activation.Email);
        if (await db.Users.AnyAsync(user => user.NormalizedEmail == normalizedEmail, ct))
            return new(null, "sign_in_required");
        var appId = await db.Applications.AsNoTracking()
            .Where(app => app.Code == ApplicationCodes.App && app.IsActive)
            .Select(app => (Guid?)app.Id).SingleOrDefaultAsync(ct);
        if (appId is null || (!forApp && settings.AppUrl is null))
            return new(null, "journey_unavailable");

        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = activation.Email,
            Email = activation.Email,
            EmailConfirmed = manual is null && proof?.FromCheckout != true,
            FirstName = firstName,
            LastName = lastName
        };
        try
        {
            var result = await users.CreateAsync(user, request.Password);
            if (!result.Succeeded)
                return new(null, result.Errors.Any(error => error.Code.StartsWith("Duplicate", StringComparison.Ordinal))
                    ? "sign_in_required" : "password_policy");
        }
        catch (DbUpdateException error) when (
            error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return new(null, "sign_in_required");
        }

        db.UserApplications.Add(new UserApplication { UserId = user.Id, ApplicationId = appId.Value });
        var contact = deferConsent ? null : JsonSerializer.Serialize(new { name = emergencyName, phone = emergencyPhone });
        var now = DateTime.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO app.patient_profiles
                (id, user_id, first_name, last_name, email, emergency_contact, status, created_at)
            VALUES ({Guid.NewGuid()}, {user.Id}, {firstName}, {lastName}, {activation.Email}, {contact}, 'Activo', {now})
            """, ct);
        foreach (var document in documents)
        {
            var scope = document.Code == codes?.Terms ? "account-terms" : "account-privacy";
            var disclosureId = Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{document.Code}:{document.VersionId:D}")));
            var metadata = JsonSerializer.Serialize(new { source = "paid-journey-demo", ip, userAgent });
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO app.legal_document_acceptances
                    (id, user_id, legal_document_version_id, scope, locale, disclosure_id,
                     disclosure_snapshot, idempotency_key, accepted_at)
                VALUES ({Guid.NewGuid()}, {user.Id}, {document.VersionId}, {scope}, {activation.Language},
                        {disclosureId}, CAST({metadata} AS jsonb), {Guid.NewGuid()}, {now})
                """, ct);
        }

        if (manual is not null)
            activation.RecordRedemption(now, null, null);
        else if (unredeemedAppLink)
            activation.RecordRedemption(now, proof!.SessionId, proof.ExpiresAt.UtcDateTime);
        activation.LinkedUserId = user.Id;
        activation.ActivationCodeHash = null;
        activation.ActivationCodeExpiresAt = null;
        if (!user.EmailConfirmed)
        {
            // La prueba de compra no demuestra acceso al buzón. Se emite un
            // correo nuevo después del alta sin reabrir el vínculo del pago.
            activation.LastEmailRequestedAt = now;
            activation.NextEmailAttemptAt = now;
            // Un envío de bienvenida en curso lleva el enlace de la revisión anterior:
            // liberar el arrendamiento evita esperar a que venza para el correo nuevo.
            activation.EmailLeaseUntil = null;
            activation.EmailRevision++;
            activation.EmailAttempts = 0;
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(Linked(activation));
    }

    private PaidSetupView Linked(PaidActivation activation) =>
        new(activation.PaymentId, "linked", activation.Email, AppUrl: settings.AppUrl);

    private async Task<List<PaidSetupDocument>> ReadDocumentsAsync(
        PaidAccountLegalDocumentCodes codes, bool lockPublication, CancellationToken ct)
    {
        if (lockPublication)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT id FROM erp.legal_documents
                WHERE code IN ({codes.Privacy}, {codes.Terms}) ORDER BY code FOR SHARE
                """, ct);
        return await db.Database.SqlQuery<PaidSetupDocument>($"""
            SELECT d.code AS "Code", d.title AS "Title", v.content AS "Content", v.id AS "VersionId"
            FROM erp.legal_documents d
            JOIN erp.legal_document_versions v ON v.id = d.current_version_id AND d.id = v.document_id
            WHERE d.code IN ({codes.Privacy}, {codes.Terms}) AND v.is_published
            ORDER BY d.code
            """).ToListAsync(ct);
    }

    [GeneratedRegex(@"^\+[1-9][0-9]{7,14}$", RegexOptions.CultureInvariant)]
    private static partial Regex LocalPhone();
}
