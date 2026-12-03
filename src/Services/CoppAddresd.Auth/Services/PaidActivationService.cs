using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Constants;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using CoppAddresd.Auth.Interfaces;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Auth.Services;

public sealed class PaidActivationLinks(
    IDataProtectionProvider protection,
    PaidActivationDemoSettings settings)
{
    private readonly ITimeLimitedDataProtector _tokens = protection
        .CreateProtector("CoppAddresd.Auth.PaidActivationDemo.v1").ToTimeLimitedDataProtector();
    private readonly ITimeLimitedDataProtector _setup = protection
        .CreateProtector("CoppAddresd.Auth.PaidActivationSetupDemo.v1").ToTimeLimitedDataProtector();
    private readonly ITimeLimitedDataProtector _appSetup = protection
        .CreateProtector("CoppAddresd.Auth.PaidActivationAppSetupDemo.v1").ToTimeLimitedDataProtector();
    private readonly ITimeLimitedDataProtector _checkout = protection
        .CreateProtector("CoppAddresd.Auth.PaidCheckoutEmailVerification.v1").ToTimeLimitedDataProtector();
    private readonly ITimeLimitedDataProtector _availability = protection
        .CreateProtector("CoppAddresd.Auth.PaidCheckoutEmailAvailability.v1").ToTimeLimitedDataProtector();

    // Availability is not proof of inbox ownership. Never accept it in the status or recovery endpoints.
    public string IssueCheckoutAvailability(string email) =>
        _availability.Protect(JsonSerializer.Serialize(new PaidCheckoutAvailability(email)), TimeSpan.FromMinutes(10));

    public PaidCheckoutAvailability? ReadCheckoutAvailability(string? token) =>
        ReadProof<PaidCheckoutAvailability>(token, _availability);

    public string IssueCheckoutVerification(string email, string language)
    {
        var token = _checkout.Protect(JsonSerializer.Serialize(new PaidCheckoutIdentity(email, language)),
            TimeSpan.FromMinutes(20));
        return new Uri(settings.WebOrigin!, "/membresia")
            + $"#checkoutToken={Uri.EscapeDataString(token)}";
    }

    public PaidCheckoutIdentity? ReadCheckoutVerification(string? token) => ReadProof<PaidCheckoutIdentity>(token, _checkout);

    public string Issue(PaidActivation activation)
    {
        var path = PaidActivationDemoSettings.WelcomePath(activation.Language == "en");
        var token = _tokens.Protect(Payload(activation), settings.LinkLifetime);
        return new Uri(settings.WebOrigin!, path)
            + $"#paymentId={activation.PaymentId:D}&token={Uri.EscapeDataString(token)}&lang={activation.Language}";
    }

    public DateTimeOffset? ValidUntil(PaidActivation activation, string token)
    {
        if (token.Length is 0 or > 2048)
            return null;

        try
        {
            return _tokens.Unprotect(token, out var expiresAt) == Payload(activation) ? expiresAt : null;
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return null;
        }
    }

    public string IssueSetup(PaidSetupProof proof) =>
        _setup.Protect(JsonSerializer.Serialize(proof), proof.ExpiresAt);

    public PaidSetupProof? ReadSetup(string? cookie) => ReadProof<PaidSetupProof>(cookie, _setup);

    public string IssueAppSetup(PaidSetupProof proof) =>
        _appSetup.Protect(JsonSerializer.Serialize(proof), proof.ExpiresAt);

    public PaidSetupProof? ReadAppSetup(string? ticket) => ReadProof<PaidSetupProof>(ticket, _appSetup);

    private static T? ReadProof<T>(string? value, ITimeLimitedDataProtector protector) where T : class
    {
        if (string.IsNullOrEmpty(value) || value.Length > 2048)
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(protector.Unprotect(value));
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    private static string Payload(PaidActivation activation) =>
        FormattableString.Invariant($"{activation.PaymentId:D}:{activation.EmailRevision}");
}

public sealed record PaidCheckoutIdentity(string Email, string Language);
public sealed record PaidCheckoutAvailability(string Email);
public sealed record PaidCheckoutState(string Status, Guid? PendingPaymentId = null);
public enum PaidAppActivationRequestOutcome { EmailRequested, AlreadyRegistered, NoPaidMembership, InProgress }

public sealed record PaidSetupProof(Guid PaymentId, Guid SessionId, int Revision, DateTimeOffset ExpiresAt)
{
    public bool Matches(PaidActivation activation) =>
        activation.PaymentId == PaymentId && activation.EmailRevision == Revision
        && ExpiresAt > DateTimeOffset.UtcNow;

    public bool OwnsRedeemedSession(PaidActivation activation) =>
        Matches(activation) && activation.SetupSessionId == SessionId
        && activation.SetupSessionExpiresAt > DateTime.UtcNow;
}

public sealed record PaidActivationReceipt(Guid PaymentId, string Plan, int AmountCents, string Currency,
    string MembershipStatus, DateTime ExpiresAt, int MembershipRevision, bool MembershipPaid, string SupportReference);

public enum PaidActivationState
{
    Invalid,
    SignInRequired,
    SetupRequired,
    Linked,
}

public sealed record PaidActivationResult(PaidActivationState State, string? Email = null);

public enum PaidWelcomeResendOutcome
{
    Queued,
    NotFound,
    NotEligible,
    EmailUnavailable,
}

public sealed class PaidActivationService(
    AuthDbContext db,
    UserManager<ApplicationUser> users,
    IPatientAccessGuard patientAccess,
    PaidActivationLinks links,
    PaidActivationDemoSettings settings)
{
    public async Task<PaidActivationReceipt?> ConfirmPublicAsync(
        Guid paymentId, string email, string? memberName, string plan, string language, Guid checkoutKey,
        bool requireUnusedEmail, CancellationToken ct)
    {
        // La exclusión por destinatario se comparte entre réplicas. Reintentar el
        // mismo pago sigue siendo idempotente y no vuelve a encolar el correo.
        var normalizedEmail = users.NormalizeEmail(email)!;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({paymentId.ToString("D")}, 195))", ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({normalizedEmail}, 116))", ct);

        var existing = await db.PaidActivations.AsNoTracking().SingleOrDefaultAsync(x => x.PaymentId == paymentId, ct);
        if (existing is not null)
            return users.NormalizeEmail(existing.Email) == normalizedEmail && existing.Plan == plan
                && existing.CheckoutKeyHash is { } hash
                && CryptographicOperations.FixedTimeEquals(hash, PaidMembershipDemoService.HashCheckoutKey(checkoutKey))
                ? PaidMembershipDemoService.Receipt(existing, DateTime.UtcNow) : null;

        var blocked = requireUnusedEmail ? await CheckoutEmailInUseAsync(email, ct)
            : (await CheckoutStateAsync(email, ct)).Status != "eligible";
        if (blocked)
            return null;

        var receipt = await ConfirmAsync(paymentId, email, memberName, plan, language, false, checkoutKey, ct);
        await transaction.CommitAsync(ct);
        return receipt;
    }

    public async Task<PaidCheckoutState> CheckoutStateAsync(string email, CancellationToken ct)
    {
        var normalizedEmail = users.NormalizeEmail(email)!;
        var owner = await CheckoutOwnerAsync(normalizedEmail, ct);
        return await CheckoutStateAsync(normalizedEmail, owner, ct);
    }

    public async Task<bool> CheckoutEmailInUseAsync(string email, CancellationToken ct)
    {
        var normalizedEmail = users.NormalizeEmail(email)!;
        return await CheckoutOwnerAsync(normalizedEmail, ct) is not null
            || (await CheckoutStateAsync(normalizedEmail, owner: null, ct)).Status != "eligible";
    }

    public async Task<PaidAppActivationRequestOutcome> RequestAppActivationAsync(string email, CancellationToken ct)
    {
        var normalizedEmail = users.NormalizeEmail(email)!;
        if (await CheckoutOwnerAsync(normalizedEmail, ct) is not null)
            return PaidAppActivationRequestOutcome.AlreadyRegistered;

        var state = await CheckoutStateAsync(normalizedEmail, owner: null, ct);
        if (state.Status == "active_membership")
            return PaidAppActivationRequestOutcome.AlreadyRegistered;
        if (state.PendingPaymentId is not { } paymentId)
            return PaidAppActivationRequestOutcome.NoPaidMembership;

        // Send only to the address fixed on the original purchase; never return a setup proof here.
        if (await QueueResendAsync(paymentId, requireIdle: true, ct) == 1)
            return PaidAppActivationRequestOutcome.EmailRequested;

        var purchase = await db.PaidActivations.AsNoTracking()
            .SingleOrDefaultAsync(row => row.PaymentId == paymentId, ct);
        if (purchase?.LinkedUserId is not null || await CheckoutOwnerAsync(normalizedEmail, ct) is not null)
            return PaidAppActivationRequestOutcome.AlreadyRegistered;
        if (purchase is null || !PaidMembershipDemoService.IsActive(purchase, DateTime.UtcNow))
            return PaidAppActivationRequestOutcome.NoPaidMembership;

        // A new purchase already queues the welcome email. Preserve it rather than
        // rotating the link while the worker is sending it or setup has started.
        return purchase.RedeemedAt is null
            ? PaidAppActivationRequestOutcome.EmailRequested
            : PaidAppActivationRequestOutcome.InProgress;
    }

    private Task<Guid?> CheckoutOwnerAsync(string normalizedEmail, CancellationToken ct) =>
        db.Users.AsNoTracking().Where(user => user.NormalizedEmail == normalizedEmail)
            .Select(user => (Guid?)user.Id).FirstOrDefaultAsync(ct);

    private async Task<PaidCheckoutState> CheckoutStateAsync(string normalizedEmail, Guid? owner, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var payment = await db.PaidActivations.AsNoTracking()
            .Where(x => (x.Email.ToUpper() == normalizedEmail || owner != null && x.LinkedUserId == owner)
                && x.MembershipPaid && x.MembershipState == "active"
                && (x.MembershipExpiresAt ?? x.ConfirmedAt.AddMonths(x.Plan == "annual" ? 12 : 1)) > now)
            .OrderByDescending(x => x.LinkedUserId != null).ThenByDescending(x => x.ConfirmedAt)
            .Select(x => new { x.PaymentId, x.LinkedUserId }).FirstOrDefaultAsync(ct);
        return payment is null ? new("eligible")
            : payment.LinkedUserId is not null ? new("active_membership")
            : new("activation_pending", payment.PaymentId);
    }

    public async Task<PaidActivationReceipt> ConfirmAsync(
        Guid paymentId, string email, string? memberName, string plan, string language, bool trial, Guid? checkoutKey, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var amountCents = plan == "annual" ? 11976 : 1996;
        var hash = checkoutKey is { } key ? PaidMembershipDemoService.HashCheckoutKey(key) : null;
        var state = trial ? "trial" : "active";
        var expiresAt = trial ? now.AddDays(PaidMembershipDemoService.TrialDays)
            : PaidMembershipDemoService.AddPeriod(now, plan);
        DateTime? emailAttempt = trial ? null : now;
        DateTime? trialStartedAt = trial ? now : null;
        // El registro original conserva el pagador y encarga el correo en la misma escritura.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO auth."PaidActivations"
                ("PaymentId", "Email", "MemberName", "Plan", "AmountCents", "Language", "ConfirmedAt", "TrialStartedAt", "LastEmailRequestedAt",
                 "NextEmailAttemptAt", "EmailRevision", "EmailAttempts", "MembershipState",
                 "MembershipExpiresAt", "MembershipPaid", "MembershipRevision", "CheckoutKeyHash")
            VALUES ({paymentId}, {email}, {memberName}, {plan}, {amountCents}, {language}, {now}, {trialStartedAt}, {now}, {emailAttempt}, 1, 0,
                    {state}, {expiresAt}, {!trial}, 0, {hash})
            ON CONFLICT ("PaymentId") DO NOTHING
            """, ct);
        return (await ReceiptAsync(paymentId, ct))!;
    }

    public async Task<PaidActivationReceipt?> ReceiptAsync(Guid paymentId, CancellationToken ct)
    {
        var row = await db.PaidActivations.AsNoTracking().SingleOrDefaultAsync(x => x.PaymentId == paymentId, ct);
        return row is null ? null : PaidMembershipDemoService.Receipt(row, DateTime.UtcNow);
    }

    public Task<PaidSetupProof?> PrepareAsync(Guid paymentId, string token, CancellationToken ct) =>
        PrepareCoreAsync(paymentId, token, inheritLinkExpiration: false, ct);

    public Task<PaidSetupProof?> PrepareAppAsync(Guid paymentId, string token, CancellationToken ct) =>
        PrepareCoreAsync(paymentId, token, inheritLinkExpiration: true, ct);

    private async Task<PaidSetupProof?> PrepareCoreAsync(
        Guid paymentId, string token, bool inheritLinkExpiration, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var activation = await db.PaidActivations.AsNoTracking()
            .SingleOrDefaultAsync(row => row.PaymentId == paymentId, ct);
        if (activation is null || !PaidMembershipDemoService.IsActive(activation, now.UtcDateTime)
            || !settings.AllowsRecipient(activation.Email) || activation.RedeemedAt is not null
            || links.ValidUntil(activation, token) is not { } linkExpiresAt)
            return null;

        var setupExpiresAt = now.AddMinutes(30);
        if (inheritLinkExpiration && linkExpiresAt < setupExpiresAt)
            setupExpiresAt = linkExpiresAt;
        return new(paymentId, Guid.NewGuid(), activation.EmailRevision, setupExpiresAt);
    }

    public async Task ResendAsync(Guid paymentId, Guid? checkoutKey, CancellationToken ct)
    {
        if (settings.RequiresCheckoutKey)
        {
            var purchase = await db.PaidActivations.AsNoTracking()
                .Where(activation => activation.PaymentId == paymentId)
                .Select(activation => new { activation.Email, activation.CheckoutKeyHash })
                .SingleOrDefaultAsync(ct);
            if (checkoutKey is not { } key || purchase?.CheckoutKeyHash is not { } hash
                || !settings.AllowsRecipient(purchase.Email)
                || !CryptographicOperations.FixedTimeEquals(hash, PaidMembershipDemoService.HashCheckoutKey(key)))
                return;
        }

        await QueueResendAsync(paymentId, requireIdle: false, ct);
    }

    public async Task<PaidWelcomeResendOutcome> ResendFromErpAsync(Guid paymentId, CancellationToken ct)
    {
        if (settings.WebOrigin is null)
            return PaidWelcomeResendOutcome.EmailUnavailable;

        // El destinatario lo fija el recibo original; el operador no proporciona correo ni clave.
        var email = await db.PaidActivations.AsNoTracking()
            .Where(activation => activation.PaymentId == paymentId)
            .Select(activation => activation.Email)
            .SingleOrDefaultAsync(ct);
        if (email is null)
            return PaidWelcomeResendOutcome.NotFound;
        if (!settings.AllowsRecipient(email))
            return PaidWelcomeResendOutcome.NotEligible;

        return await QueueResendAsync(paymentId, requireIdle: true, ct) == 1
            ? PaidWelcomeResendOutcome.Queued
            : PaidWelcomeResendOutcome.NotEligible;
    }

    private Task<int> QueueResendAsync(Guid paymentId, bool requireIdle, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var eligibleSince = now.AddSeconds(-5);
        // Una sola actualización condicional evita reabrir una cuenta vinculada o duplicar la cola.
        return db.PaidActivations
            .Where(activation =>
                activation.PaymentId == paymentId && activation.MembershipPaid && activation.MembershipState == "active"
                && (activation.MembershipExpiresAt ?? activation.ConfirmedAt.AddMonths(activation.Plan == "annual" ? 12 : 1)) > now
                && (activation.RedeemedAt == null
                    || activation.LinkedUserId == null && activation.SetupSessionExpiresAt <= now)
                && (!requireIdle || activation.LinkedUserId == null
                    && activation.NextEmailAttemptAt == null
                    && (activation.EmailLeaseUntil == null || activation.EmailLeaseUntil <= now))
                && activation.LastEmailRequestedAt <= eligibleSince)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(activation => activation.LastEmailRequestedAt, now)
                .SetProperty(activation => activation.NextEmailAttemptAt, now)
                .SetProperty(activation => activation.EmailLeaseUntil, (DateTime?)null)
                .SetProperty(activation => activation.RedeemedAt, (DateTime?)null)
                .SetProperty(activation => activation.SetupSessionId, (Guid?)null)
                .SetProperty(activation => activation.SetupSessionExpiresAt, (DateTime?)null)
                .SetProperty(activation => activation.EmailRevision, activation => activation.EmailRevision + 1)
                .SetProperty(activation => activation.EmailAttempts, 0),
                ct);
    }

    public Task<bool> HasLinkedPaidJourneyAsync(Guid userId, CancellationToken ct) =>
        db.PaidActivations.AnyAsync(row => row.LinkedUserId == userId
            && row.RedeemedAt != null && row.MembershipPaid, ct);

    public Task<PaidActivationResult> RedeemAsync(
        Guid paymentId, string? token, PaidSetupProof? proof, ClaimsPrincipal principal, CancellationToken ct) =>
        RedeemCoreAsync(paymentId, token, proof, principal, existingAccountOnly: false, ct);

    public Task<PaidActivationResult> RedeemAppAsync(
        PaidSetupProof proof, ClaimsPrincipal principal, CancellationToken ct) =>
        RedeemCoreAsync(proof.PaymentId, token: null, proof, principal, existingAccountOnly: true, ct);

    private async Task<PaidActivationResult> RedeemCoreAsync(
        Guid paymentId, string? token, PaidSetupProof? proof, ClaimsPrincipal principal,
        bool existingAccountOnly, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var activation = await db.PaidActivations
            .FromSqlInterpolated($"""SELECT * FROM auth."PaidActivations" WHERE "PaymentId" = {paymentId} FOR UPDATE""")
            .SingleOrDefaultAsync(ct);
        if (activation is null || !PaidMembershipDemoService.IsActive(activation, DateTime.UtcNow)
            || !settings.AllowsRecipient(activation.Email))
            return new(PaidActivationState.Invalid);
        var ownsSession = proof?.OwnsRedeemedSession(activation) == true;
        if (!existingAccountOnly && ownsSession && activation.LinkedUserId is not null)
            return new(PaidActivationState.Linked);
        if (!ownsSession && (activation.RedeemedAt is not null
            || (proof is not null ? !proof.Matches(activation) : token is null || links.ValidUntil(activation, token) is null)))
            return new(PaidActivationState.Invalid);

        var normalizedEmail = users.NormalizeEmail(activation.Email);
        // El correo no puede cambiar mientras se vincula el pago a esa cuenta.
        var accounts = await db.Users
            .FromSqlInterpolated($"""
                SELECT * FROM auth."Users"
                WHERE "NormalizedEmail" = {normalizedEmail}
                LIMIT 2 FOR SHARE
                """)
            .AsNoTracking()
            .Select(user => new { user.Id, user.Email, user.IsActive, user.SecurityStamp })
            .ToListAsync(ct);
        if (accounts.Count > 1)
            return new(PaidActivationState.Invalid);

        var account = accounts.SingleOrDefault();
        if (account is null && existingAccountOnly)
            return new(PaidActivationState.Invalid);
        if (account is null && ownsSession)
            return new(PaidActivationState.SetupRequired);
        if (account is not null)
        {
            if (principal.Identity?.IsAuthenticated != true || !principal.HasClaim("aud", ApplicationCodes.App))
                return new(PaidActivationState.SignInRequired, account.Email);

            if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)
                || actor != account.Id
                || !account.IsActive
                || account.SecurityStamp != principal.FindFirstValue("security_stamp")
                || !long.TryParse(principal.FindFirstValue("application_session_version"), out var sessionVersion)
                || !await db.UserApplications.AnyAsync(access =>
                    access.UserId == actor
                    && access.Application.Code == ApplicationCodes.App
                    && access.Application.IsActive
                    && !access.IsSuspended
                    && access.SessionVersion == sessionVersion, ct)
                || await patientAccess.IsBlockedAsync(actor, ct))
            {
                return new(PaidActivationState.Invalid);
            }

            if (existingAccountOnly && activation.LinkedUserId is { } linkedUserId)
                return new(linkedUserId == actor ? PaidActivationState.Linked : PaidActivationState.Invalid);

            activation.LinkedUserId = actor;
        }

        activation.RecordRedemption(DateTime.UtcNow, proof?.SessionId, proof?.ExpiresAt.UtcDateTime);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(account is null ? PaidActivationState.SetupRequired : PaidActivationState.Linked);
    }
}
