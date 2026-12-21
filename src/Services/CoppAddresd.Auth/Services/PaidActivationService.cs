using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    private readonly IDataProtector _activationCodeHash =
        protection.CreateProtector("CoppAddresd.Auth.PaidActivationCodeHash.v1");
    private readonly ITimeLimitedDataProtector _checkoutHandoff =
        protection.CreateProtector("CoppAddresd.Auth.PaidCheckoutAppHandoff.v1").ToTimeLimitedDataProtector();

    private const string CodeAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    // Deterministic for authenticated receipt retries. Only the paying client knows the random checkout key.
    internal static string CheckoutActivationCode(Guid checkoutKey, Guid paymentId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"paid-activation-code:v1:{paymentId:N}:{checkoutKey:N}"));
        var value = ((ulong)bytes[0] << 32) | ((ulong)bytes[1] << 24) | ((ulong)bytes[2] << 16)
            | ((ulong)bytes[3] << 8) | bytes[4];
        Span<char> code = stackalloc char[9];
        code[4] = '-';
        for (var i = 8; i >= 0; i--)
        {
            if (i == 4) continue;
            code[i] = CodeAlphabet[(int)(value & 31)];
            value >>= 5;
        }
        return new string(code);
    }

    internal byte[] ProtectActivationCode(Guid paymentId, string code) =>
        _activationCodeHash.Protect(CodeHash(paymentId, code.Replace("-", "", StringComparison.Ordinal)));

    internal bool MatchesActivationCode(PaidActivation activation, string code, DateTime now)
    {
        if (activation.ActivationCodeExpiresAt is not { } expires || expires <= now
            || activation.ActivationCodeHash is not { } protectedHash)
            return false;
        var normalized = code.Trim().Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();
        if (normalized.Length != 8 || normalized.Any(c => !CodeAlphabet.Contains(c)))
            return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(
                _activationCodeHash.Unprotect(protectedHash), CodeHash(activation.PaymentId, normalized));
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static byte[] CodeHash(Guid paymentId, string normalized) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"{paymentId:N}:{normalized}"));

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
        var token = _tokens.Protect(Payload(activation), settings.LinkLifetime);
        return WelcomeUrl(activation, token);
    }

    internal string IssueCheckoutHandoff(PaidActivation activation) =>
        WelcomeUrl(activation, _checkoutHandoff.Protect(Payload(activation),
            new DateTimeOffset(activation.ActivationCodeExpiresAt!.Value, TimeSpan.Zero)));

    private string WelcomeUrl(PaidActivation activation, string token)
    {
        var path = PaidActivationDemoSettings.WelcomePath(activation.Language == "en");
        return new Uri(settings.WebOrigin!, path)
            + $"#paymentId={activation.PaymentId:D}&token={Uri.EscapeDataString(token)}&lang={activation.Language}";
    }

    public DateTimeOffset? ValidUntil(PaidActivation activation, string token) =>
        ValidUntil(activation, token, _tokens);

    internal DateTimeOffset? CheckoutHandoffValidUntil(PaidActivation activation, string token) =>
        activation.ActivationCodeHash is not null && activation.ActivationCodeExpiresAt > DateTime.UtcNow
            ? ValidUntil(activation, token, _checkoutHandoff)
            : null;

    private static DateTimeOffset? ValidUntil(PaidActivation activation, string token,
        ITimeLimitedDataProtector protector)
    {
        if (token.Length is 0 or > 2048)
            return null;

        try
        {
            return protector.Unprotect(token, out var expiresAt) == Payload(activation) ? expiresAt : null;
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
public sealed record PaidManualActivation(string Status, Guid? PaymentId = null, bool CodeAvailable = false);

public sealed record PaidSetupProof(Guid PaymentId, Guid SessionId, int Revision, DateTimeOffset ExpiresAt,
    bool FromCheckout = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? VerifyEmailFor = null)
{
    public bool Matches(PaidActivation activation) =>
        activation.PaymentId == PaymentId && activation.EmailRevision == Revision
        && ExpiresAt > DateTimeOffset.UtcNow;

    public bool OwnsRedeemedSession(PaidActivation activation) =>
        VerifyEmailFor is null && Matches(activation) && activation.SetupSessionId == SessionId
        && activation.SetupSessionExpiresAt > DateTime.UtcNow;

    // Solo reintenta una lectura de un alta ya vinculada. El correo de
    // confirmación rota la revisión, pero conserva la sesión de alta.
    internal bool OwnsCompletedCheckout(PaidActivation activation) =>
        VerifyEmailFor is null && FromCheckout && activation.PaymentId == PaymentId
        && activation.LinkedUserId is not null && activation.RedeemedAt is not null
        && activation.SetupSessionId == SessionId && ExpiresAt > DateTimeOffset.UtcNow
        && activation.SetupSessionExpiresAt > DateTime.UtcNow;
}

public sealed record PaidActivationReceipt(Guid PaymentId, string Plan, int AmountCents, string Currency,
    string MembershipStatus, DateTime ExpiresAt, int MembershipRevision, bool MembershipPaid, string SupportReference,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ActivationCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? ActivationCodeExpiresAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ActivationUrl = null);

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
    internal static readonly TimeSpan ActivationCodeLifetime = TimeSpan.FromDays(2);

    internal static int PriceCents(string plan) => plan == "annual" ? 11976 : 1996;

    private const string EmailVerificationProvider = "PaidActivationEmailVerification";

    public async Task<PaidActivationReceipt?> ConfirmPublicAsync(
        Guid paymentId, string email, string? memberName, string plan, string language, Guid checkoutKey,
        bool requireUnusedEmail, CancellationToken ct)
    {
        // La exclusión por destinatario se comparte entre réplicas. Reintentar el
        // mismo pago sigue siendo idempotente y no vuelve a encolar el correo.
        var normalizedEmail = users.NormalizeEmail(email)!;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockCheckoutAsync(paymentId, email, ct);

        var existing = await db.PaidActivations.AsNoTracking().SingleOrDefaultAsync(x => x.PaymentId == paymentId, ct);
        if (existing is not null)
            return existing.MembershipState != PaidActivation.DeletedState
                && users.NormalizeEmail(existing.Email) == normalizedEmail && existing.Plan == plan
                && existing.CheckoutKeyHash is { } hash
                && CryptographicOperations.FixedTimeEquals(hash, PaidMembershipDemoService.HashCheckoutKey(checkoutKey))
                ? PublicReceipt(existing, checkoutKey, requireUnusedEmail) : null;

        var blocked = requireUnusedEmail ? await CheckoutEmailInUseAsync(email, ct)
            : (await CheckoutStateAsync(email, ct)).Status != "eligible";
        if (blocked)
            return null;

        await ConfirmAsync(paymentId, email, memberName, plan, language, false, checkoutKey, ct,
            includeActivationCode: requireUnusedEmail);
        var created = await db.PaidActivations.AsNoTracking().SingleAsync(x => x.PaymentId == paymentId, ct);
        await transaction.CommitAsync(ct);
        return PublicReceipt(created, checkoutKey, requireUnusedEmail);
    }

    /// <summary>Serializa por compra y por destinatario entre réplicas. Requiere una transacción abierta.</summary>
    internal async Task LockCheckoutAsync(Guid paymentId, string email, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({paymentId.ToString("D")}, 195))", ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({users.NormalizeEmail(email)!}, 116))", ct);
    }

    /// <summary>Recibo con código de activación para quien conserva la clave de su compra.</summary>
    internal async Task<PaidActivationReceipt?> CheckoutReceiptAsync(Guid paymentId, Guid checkoutKey, CancellationToken ct)
    {
        var payment = await db.PaidActivations.AsNoTracking().SingleOrDefaultAsync(
            x => x.PaymentId == paymentId && x.MembershipState != PaidActivation.DeletedState, ct);
        return payment?.CheckoutKeyHash is { } hash
            && CryptographicOperations.FixedTimeEquals(hash, PaidMembershipDemoService.HashCheckoutKey(checkoutKey))
            ? PublicReceipt(payment, checkoutKey, includeActivationCode: true) : null;
    }

    private PaidActivationReceipt PublicReceipt(PaidActivation payment, Guid checkoutKey, bool includeActivationCode)
    {
        var now = DateTime.UtcNow;
        var receipt = PaidMembershipDemoService.Receipt(payment, now);
        if (!includeActivationCode || !PaidMembershipDemoService.IsActive(payment, now)
            || payment.LinkedUserId is not null || payment.RedeemedAt is not null)
            return receipt;
        var code = PaidActivationLinks.CheckoutActivationCode(checkoutKey, payment.PaymentId);
        return links.MatchesActivationCode(payment, code, now)
            ? receipt with { ActivationCode = code, ActivationCodeExpiresAt = payment.ActivationCodeExpiresAt,
                ActivationUrl = links.IssueCheckoutHandoff(payment) }
            : receipt;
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

    public async Task<PaidManualActivation> CheckManualActivationAsync(string email, CancellationToken ct)
    {
        var normalizedEmail = users.NormalizeEmail(email)!;
        if (await CheckoutOwnerAsync(normalizedEmail, ct) is not null)
            return new("registered");

        var state = await CheckoutStateAsync(normalizedEmail, owner: null, ct);
        if (state.Status == "active_membership")
            return new("registered");
        if (state.PendingPaymentId is not { } paymentId)
            return new("no_membership");

        var purchase = await db.PaidActivations.AsNoTracking()
            .SingleOrDefaultAsync(row => row.PaymentId == paymentId, ct);
        if (purchase?.LinkedUserId is not null || await CheckoutOwnerAsync(normalizedEmail, ct) is not null)
            return new("registered");
        if (purchase is null || !PaidMembershipDemoService.IsActive(purchase, DateTime.UtcNow))
            return new("no_membership");
        return new("eligible", paymentId, purchase.ActivationCodeHash is not null
            && purchase.ActivationCodeExpiresAt > DateTime.UtcNow);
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

    public async Task<PaidActivationReceipt?> ConfirmAsync(
        Guid paymentId, string email, string? memberName, string plan, string language, bool trial,
        Guid? checkoutKey, CancellationToken ct, bool includeActivationCode = false)
    {
        var now = DateTime.UtcNow;
        var amountCents = PriceCents(plan);
        var hash = checkoutKey is { } key ? PaidMembershipDemoService.HashCheckoutKey(key) : null;
        var codeHash = includeActivationCode && !trial && checkoutKey is { } codeKey
            ? links.ProtectActivationCode(paymentId, PaidActivationLinks.CheckoutActivationCode(codeKey, paymentId)) : null;
        DateTime? codeExpiresAt = codeHash is not null ? now.Add(ActivationCodeLifetime) : null;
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
                 "MembershipExpiresAt", "MembershipPaid", "MembershipRevision", "CheckoutKeyHash",
                 "ActivationCodeHash", "ActivationCodeExpiresAt")
            VALUES ({paymentId}, {email}, {memberName}, {plan}, {amountCents}, {language}, {now}, {trialStartedAt}, {now}, {emailAttempt}, 1, 0,
                    {state}, {expiresAt}, {!trial}, 0, {hash}, {codeHash}, {codeExpiresAt})
            ON CONFLICT ("PaymentId") DO NOTHING
            """, ct);
        return await ReceiptAsync(paymentId, ct);
    }

    public async Task<PaidActivationReceipt?> ReceiptAsync(Guid paymentId, CancellationToken ct)
    {
        var row = await db.PaidActivations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.PaymentId == paymentId && x.MembershipState != PaidActivation.DeletedState, ct);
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
            || !settings.AllowsRecipient(activation.Email))
            return null;

        var emailLinkExpiresAt = links.ValidUntil(activation, token);
        if (activation.RedeemedAt is not null)
        {
            if (!inheritLinkExpiration || emailLinkExpiresAt is not { } mailExpiresAt
                || activation.LinkedUserId is not { } linkedUserId
                || !await CanPrepareLinkedEmailAsync(db, users, activation, linkedUserId, ct))
                return null;

            return new(paymentId, Guid.NewGuid(), activation.EmailRevision,
                mailExpiresAt < now.AddMinutes(30) ? mailExpiresAt : now.AddMinutes(30),
                VerifyEmailFor: linkedUserId);
        }

        var fromCheckout = emailLinkExpiresAt is null;
        var validUntil = emailLinkExpiresAt ?? (inheritLinkExpiration
            ? links.CheckoutHandoffValidUntil(activation, token) : null);
        if (validUntil is not { } linkExpiresAt)
            return null;
        var setupExpiresAt = now.AddMinutes(30);
        if (inheritLinkExpiration && linkExpiresAt < setupExpiresAt)
            setupExpiresAt = linkExpiresAt;
        return new(paymentId, Guid.NewGuid(), activation.EmailRevision, setupExpiresAt, FromCheckout: fromCheckout);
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

    public async Task<PaidWelcomeResendOutcome> ResendFromErpAsync(
        Guid paymentId, CancellationToken ct, bool allowLinkedVerification = false)
    {
        if (settings.WebOrigin is null)
            return PaidWelcomeResendOutcome.EmailUnavailable;

        // El destinatario lo fija el recibo original; el operador no proporciona correo ni clave.
        var email = await db.PaidActivations.AsNoTracking()
            .Where(activation => activation.PaymentId == paymentId && activation.MembershipState != PaidActivation.DeletedState)
            .Select(activation => activation.Email)
            .SingleOrDefaultAsync(ct);
        if (email is null)
            return PaidWelcomeResendOutcome.NotFound;
        if (!settings.AllowsRecipient(email))
            return PaidWelcomeResendOutcome.NotEligible;

        if (await QueueResendAsync(paymentId, requireIdle: true, ct) == 1)
            return PaidWelcomeResendOutcome.Queued;
        return allowLinkedVerification && await QueueLinkedVerificationAsync(paymentId, email, ct) == 1
            ? PaidWelcomeResendOutcome.Queued : PaidWelcomeResendOutcome.NotEligible;
    }

    private async Task<int> QueueLinkedVerificationAsync(Guid paymentId, string email, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var eligibleSince = now.AddSeconds(-5);
        var normalizedEmail = users.NormalizeEmail(email);
        var account = await db.PaidActivations.AsNoTracking()
            .Where(a => a.PaymentId == paymentId && a.LinkedUser != null)
            .Select(a => new { a.LinkedUserId, a.LinkedUser!.Email })
            .SingleOrDefaultAsync(ct);
        if (account?.Email is null || users.NormalizeEmail(account.Email) != normalizedEmail)
            return 0;

        // A diferencia del reenvío de alta, no reabre ni toca el canje previo.
        return await db.PaidActivations
            .Where(a => a.PaymentId == paymentId && a.Email == email && a.LinkedUserId == account.LinkedUserId
                && a.RedeemedAt != null && a.MembershipPaid && a.MembershipState == "active"
                && (a.MembershipExpiresAt ?? a.ConfirmedAt.AddMonths(a.Plan == "annual" ? 12 : 1)) > now
                && a.NextEmailAttemptAt == null && (a.EmailLeaseUntil == null || a.EmailLeaseUntil <= now)
                && a.LastEmailRequestedAt <= eligibleSince
                && a.LinkedUser != null && a.LinkedUser.IsActive && !a.LinkedUser.EmailConfirmed
                && a.LinkedUser.DeletionRequestedAt == null && a.LinkedUser.PurgedAt == null
                && a.LinkedUser.NormalizedEmail == normalizedEmail && a.LinkedUser.Email == account.Email
                && a.LinkedUser.UserApplications.Any(g => g.Application.Code == ApplicationCodes.App
                    && g.Application.IsActive && !g.IsSuspended))
            .ExecuteUpdateAsync(edit => edit
                .SetProperty(a => a.LastEmailRequestedAt, now)
                .SetProperty(a => a.NextEmailAttemptAt, now)
                .SetProperty(a => a.EmailLeaseUntil, (DateTime?)null)
                .SetProperty(a => a.EmailRevision, a => a.EmailRevision + 1)
                .SetProperty(a => a.EmailAttempts, 0), ct);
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
        if (proof?.VerifyEmailFor is { } emailOwner)
        {
            if (!existingAccountOnly
                || !await ConfirmLinkedEmailAsync(activation, proof, emailOwner, principal, ct))
                return new(PaidActivationState.Invalid);
            await transaction.CommitAsync(ct);
            return new(PaidActivationState.Linked);
        }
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
            activation.ActivationCodeHash = null;
            activation.ActivationCodeExpiresAt = null;
        }

        activation.RecordRedemption(DateTime.UtcNow, proof?.SessionId, proof?.ExpiresAt.UtcDateTime);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(account is null ? PaidActivationState.SetupRequired : PaidActivationState.Linked);
    }

    internal static async Task<bool> CanPrepareLinkedEmailAsync(
        AuthDbContext db, UserManager<ApplicationUser> users, PaidActivation activation, Guid userId, CancellationToken ct)
    {
        var normalizedEmail = users.NormalizeEmail(activation.Email);
        if (string.IsNullOrWhiteSpace(normalizedEmail))
            return false;
        var account = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId && u.IsActive && !u.EmailConfirmed
                && u.DeletionRequestedAt == null && u.PurgedAt == null && u.NormalizedEmail == normalizedEmail)
            .Select(u => u.Email).SingleOrDefaultAsync(ct);
        var name = EmailVerificationName(activation);
        var revision = EmailVerificationRevision(activation);
        return account is not null && users.NormalizeEmail(account) == normalizedEmail
            && !await db.UserTokens.AnyAsync(t => t.UserId == userId && t.LoginProvider == EmailVerificationProvider
                && t.Name == name && t.Value == revision, ct);
    }

    private async Task<bool> ConfirmLinkedEmailAsync(
        PaidActivation activation, PaidSetupProof proof, Guid owner, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (proof.FromCheckout || !proof.Matches(activation) || activation.LinkedUserId != owner
            || activation.RedeemedAt is null || principal.Identity?.IsAuthenticated != true
            || !principal.HasClaim("aud", ApplicationCodes.App)
            || !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var actor) || actor != owner
            || !long.TryParse(principal.FindFirstValue("application_session_version"), CultureInfo.InvariantCulture,
                out var sessionVersion))
            return false;

        // Primero se bloquea el pago, luego la identidad y el acceso. El
        // correo, el sello y la versión de sesión no pueden cambiar al guardar.
        var account = await db.Users.FromSqlInterpolated(
                $"""SELECT * FROM auth."Users" WHERE "Id" = {owner} FOR UPDATE""")
            .SingleOrDefaultAsync(ct);
        var normalizedEmail = users.NormalizeEmail(activation.Email);
        if (account is null || string.IsNullOrWhiteSpace(normalizedEmail) || !account.IsActive || account.EmailConfirmed
            || account.DeletionRequestedAt is not null || account.PurgedAt is not null
            || account.NormalizedEmail != normalizedEmail || users.NormalizeEmail(account.Email) != normalizedEmail
            || string.IsNullOrEmpty(account.SecurityStamp)
            || account.SecurityStamp != principal.FindFirstValue("security_stamp"))
            return false;

        var activeGrant = await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value"
            FROM auth."UserApplications" AS g JOIN auth."Applications" AS a ON a."Id" = g."ApplicationId"
            WHERE g."UserId" = {owner} AND a."Code" = {ApplicationCodes.App} AND a."IsActive"
                AND NOT g."IsSuspended" AND g."SessionVersion" = {sessionVersion}
            FOR SHARE OF g, a
            """).ToListAsync(ct);
        if (activeGrant.Count != 1 || await patientAccess.IsBlockedAsync(owner, ct))
            return false;

        var name = EmailVerificationName(activation);
        var revision = EmailVerificationRevision(activation);
        var receipt = await db.UserTokens.FindAsync([owner, EmailVerificationProvider, name], ct);
        if (receipt?.Value == revision || !proof.Matches(activation)
            || !PaidMembershipDemoService.IsActive(activation, DateTime.UtcNow))
            return false;
        if (receipt is null)
            db.UserTokens.Add(new() { UserId = owner, LoginProvider = EmailVerificationProvider, Name = name, Value = revision });
        else
            receipt.Value = revision;

        // Consume esta revisión aun si más tarde cambia y vuelve el correo.
        // El alcance y la sesión ya emitida se conservan: no se vuelve a vincular.
        account.EmailConfirmed = true;
        account.ConcurrencyStamp = Guid.NewGuid().ToString();
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static string EmailVerificationName(PaidActivation activation) => activation.PaymentId.ToString("N");
    private static string EmailVerificationRevision(PaidActivation activation) =>
        activation.EmailRevision.ToString(CultureInfo.InvariantCulture);
}
