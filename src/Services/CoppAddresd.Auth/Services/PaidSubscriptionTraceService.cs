using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Auth.Services;

public sealed record PaidSubscriptionTraceItem(
    Guid PaymentId, string Email, string Plan, int AmountCents, string Currency, string Mode,
    string Status, DateTime ConfirmedAt, DateTime ExpiresAt, string EmailStatus,
    string SupportReference, string? MemberName);

public sealed record PaidSubscriptionTracePage(
    IReadOnlyList<PaidSubscriptionTraceItem> Items, int Total, int Page, int PageSize);

public sealed record PaidSubscriptionTraceDetail(
    PaidSubscriptionTraceItem Subscription, bool AccountLinked, DateTime? RedeemedAt,
    PaidSubscriptionEmailTrace Email, IReadOnlyList<PaidSubscriptionTraceEvent> Events, bool CanDelete);

public enum PaidSubscriptionDeleteOutcome { Deleted, NotFound, NotEligible }

public sealed record PaidSubscriptionEmailTrace(
    string Status, DateTime? LastRequestedAt, DateTime? LastAttemptAt, int AttemptCount,
    DateTime? NextAttemptAt);

public sealed record PaidSubscriptionTraceEvent(string Kind, DateTime OccurredAt, int? AmountCents = null);

public sealed class PaidSubscriptionTraceService(AuthDbContext db)
{
    public async Task<PaidSubscriptionTracePage> ListAsync(
        string? search, string? status, DateTime? fromUtc, DateTime? beforeUtc,
        int page, int pageSize, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var rows = db.PaidActivations.AsNoTracking().Where(x => x.MembershipState != PaidActivation.DeletedState);
        if (!string.IsNullOrEmpty(search))
        {
            var escaped = search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            var pattern = $"%{escaped}%";
            var reference = search.ToUpperInvariant();
            if (reference.Length >= 9 && reference.StartsWith("AW-", StringComparison.Ordinal)
                && reference[3..].All(char.IsAsciiDigit))
            {
                rows = rows.Where(x => x.SupportReference == reference);
            }
            else if (Guid.TryParse(search, out var paymentId))
            {
                rows = rows.Where(x => x.PaymentId == paymentId);
            }
            else
            {
                rows = rows.Where(x => EF.Functions.ILike(x.Email, pattern, "\\")
                    || EF.Functions.ILike(x.SupportReference, pattern, "\\")
                    || EF.Functions.ILike(x.PaymentId.ToString(), pattern, "\\")
                    || x.MemberName != null && EF.Functions.ILike(x.MemberName, pattern, "\\")
                    || x.MemberName == null && x.LinkedUser != null
                        && EF.Functions.ILike((x.LinkedUser.FirstName + " " + x.LinkedUser.LastName).Trim(), pattern, "\\"));
            }
        }
        if (fromUtc.HasValue)
            rows = rows.Where(x => x.ConfirmedAt >= fromUtc);
        if (beforeUtc.HasValue)
            rows = rows.Where(x => x.ConfirmedAt < beforeUtc);

        // La fecha efectiva y los estados son los mismos que en el recibo
        // público. La comparación también incluye los vencimientos naturales.
        var filtered = rows.Select(x => new
        {
            Payment = x,
            Status = x.MembershipState == "canceled" ? "canceled"
                : (x.MembershipExpiresAt ?? x.ConfirmedAt.AddMonths(x.Plan == "annual" ? 12 : 1)) <= now
                    ? "expired" : x.MembershipState
        });
        if (status is not null)
            filtered = filtered.Where(x => x.Status == status);

        var total = await filtered.CountAsync(ct);
        var matching = filtered.OrderByDescending(x => x.Payment.ConfirmedAt)
            .ThenByDescending(x => x.Payment.PaymentId)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => x.Payment);

        // Una sola búsqueda del último intento por fila, acotada por la
        // ventana y resuelta en SQL mediante la clave del historial de correo.
        var pageRows = await matching.Select(x => new
        {
            x.PaymentId, x.Email, x.Plan, x.AmountCents, x.MembershipPaid, x.MembershipState,
            x.SupportReference,
            MemberName = x.MemberName ?? (x.LinkedUser == null ? null : (x.LinkedUser.FirstName + " " + x.LinkedUser.LastName).Trim()),
            x.ConfirmedAt, x.MembershipExpiresAt, x.CurrentPeriodEnd, x.Provider, x.NextEmailAttemptAt,
            LastOutcome = db.PaidActivationEmailAttempts
                .Where(attempt => attempt.PaymentId == x.PaymentId && attempt.EmailRevision == x.EmailRevision)
                .OrderByDescending(attempt => attempt.Attempt).Select(attempt => attempt.Outcome).FirstOrDefault(),
        }).ToListAsync(ct);
        var items = pageRows.Select(x => MakeItem(x.PaymentId, x.Email, x.Plan, x.AmountCents, x.MembershipState,
            x.ConfirmedAt, x.MembershipExpiresAt, now,
            EmailStatus(x.MembershipPaid, x.NextEmailAttemptAt, x.LastOutcome), x.SupportReference, x.MemberName,
            x.Provider, x.CurrentPeriodEnd)).ToArray();
        return new(items, total, page, pageSize);
    }

    public async Task<PaidSubscriptionTraceDetail?> DetailAsync(Guid paymentId, CancellationToken ct)
    {
        var payment = await db.PaidActivations.AsNoTracking()
            .Where(x => x.PaymentId == paymentId && x.MembershipState != PaidActivation.DeletedState)
            .Select(x => new
            {
                x.PaymentId, x.Email, x.Plan, x.AmountCents, x.MembershipPaid, x.MembershipState,
                x.SupportReference,
                MemberName = x.MemberName ?? (x.LinkedUser == null ? null : (x.LinkedUser.FirstName + " " + x.LinkedUser.LastName).Trim()),
                x.ConfirmedAt, x.MembershipExpiresAt, x.MembershipRevision, x.TrialStartedAt,
                x.Provider, x.CurrentPeriodEnd,
                x.LastEmailRequestedAt, x.NextEmailAttemptAt, x.EmailRevision, x.EmailAttempts,
                x.RedeemedAt, AccountLinked = x.LinkedUserId != null
            }).SingleOrDefaultAsync(ct);
        if (payment is null)
            return null;

        var changes = await db.PaidMembershipDemoEvents.AsNoTracking()
            .Where(x => x.PaymentId == paymentId && x.Revision <= payment.MembershipRevision)
            .OrderBy(x => x.Revision)
            .Select(x => new PaidSubscriptionTraceEvent(x.Kind, x.OccurredAt,
                x.Kind == "activate" || x.Kind == "renew" ? x.AmountCents : null)).ToListAsync(ct);
        var attempts = await db.PaidActivationEmailAttempts.AsNoTracking()
            .Where(x => x.PaymentId == paymentId && (x.EmailRevision < payment.EmailRevision
                || x.EmailRevision == payment.EmailRevision && x.Attempt <= payment.EmailAttempts))
            .OrderBy(x => x.EmailRevision).ThenBy(x => x.Attempt)
            .Select(x => new { x.EmailRevision, x.Outcome, x.OccurredAt }).ToListAsync(ct);
        var latest = attempts.LastOrDefault(x => x.EmailRevision == payment.EmailRevision);
        var emailStatus = EmailStatus(payment.MembershipPaid, payment.NextEmailAttemptAt, latest?.Outcome);
        var email = new PaidSubscriptionEmailTrace(emailStatus,
            payment.MembershipPaid && payment.LastEmailRequestedAt != default ? payment.LastEmailRequestedAt : null,
            latest?.OccurredAt, payment.EmailAttempts, payment.NextEmailAttemptAt);

        var events = new List<PaidSubscriptionTraceEvent>();
        if ((payment.TrialStartedAt ?? (!payment.MembershipPaid ? payment.ConfirmedAt : null)) is { } trialStartedAt)
            events.Add(new("trial_started", trialStartedAt));
        if (payment.MembershipPaid && !changes.Any(x => x.Kind == "activate"))
            events.Add(new("payment_confirmed", payment.ConfirmedAt, payment.AmountCents));
        events.AddRange(changes);
        if (email.LastRequestedAt is { } requested)
        {
            // Solo se conoce la solicitud original y, si hubo reenvíos, la
            // última. No se reconstruyen marcas intermedias que no se guardaron.
            events.Add(new("email_requested", payment.ConfirmedAt));
            if (requested != payment.ConfirmedAt)
                events.Add(new("email_requested", requested));
        }
        events.AddRange(attempts.Select(x => new PaidSubscriptionTraceEvent(x.Outcome switch
        {
            "accepted" => "smtp_accepted",
            "retrying" => "email_retrying",
            "failed" => "email_failed",
            _ => "email_skipped",
        }, x.OccurredAt)));
        if (payment.RedeemedAt is { } redeemedAt)
            events.Add(new("link_redeemed", redeemedAt));

        var subscription = MakeItem(payment.PaymentId, payment.Email, payment.Plan, payment.AmountCents,
            payment.MembershipState, payment.ConfirmedAt, payment.MembershipExpiresAt, DateTime.UtcNow, emailStatus,
            payment.SupportReference, payment.MemberName, payment.Provider, payment.CurrentPeriodEnd);
        return new(subscription, payment.AccountLinked, payment.RedeemedAt, email,
            events.OrderBy(x => x.OccurredAt).ToArray(), CanDelete(payment.Provider, payment.AccountLinked, payment.RedeemedAt));
    }

    public async Task<PaidSubscriptionDeleteOutcome> DeleteSimulatedAsync(Guid paymentId, CancellationToken ct)
    {
        // Un cobro real nunca se elimina. El mismo bloqueo de fila se usa al
        // canjear, vincular o renovar, por lo que no se elimina una cuenta recién vinculada.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var payment = await db.PaidActivations
            .FromSqlInterpolated($"""SELECT * FROM auth."PaidActivations" WHERE "PaymentId" = {paymentId} FOR UPDATE""")
            .SingleOrDefaultAsync(ct);
        if (payment is null || payment.MembershipState == PaidActivation.DeletedState)
            return PaidSubscriptionDeleteOutcome.NotFound;
        if (!CanDelete(payment.Provider, payment.LinkedUserId is not null, payment.RedeemedAt))
            return PaidSubscriptionDeleteOutcome.NotEligible;

        // Conserva la trazabilidad y el identificador del pago anterior para que
        // un reintento del checkout no pueda recrear el registro.
        payment.MembershipState = PaidActivation.DeletedState;
        payment.MembershipRevision++;
        payment.CheckoutKeyHash = null;
        payment.ActivationCodeHash = null;
        payment.ActivationCodeExpiresAt = null;
        payment.SetupSessionId = null;
        payment.SetupSessionExpiresAt = null;
        payment.NextEmailAttemptAt = null;
        payment.EmailLeaseUntil = null;
        db.PaidMembershipDemoEvents.Add(new()
        {
            PaymentId = paymentId,
            EventId = Guid.NewGuid(),
            Revision = payment.MembershipRevision,
            Kind = "delete",
            OccurredAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return PaidSubscriptionDeleteOutcome.Deleted;
    }

    private static bool CanDelete(string provider, bool accountLinked, DateTime? redeemedAt) =>
        provider != WhopSettings.LiveProvider && !accountLinked && redeemedAt is null;

    private static PaidSubscriptionTraceItem MakeItem(
        Guid paymentId, string email, string plan, int amountCents, string membershipState,
        DateTime confirmedAt, DateTime? membershipExpiresAt, DateTime now, string emailStatus,
        string supportReference, string? memberName, string provider, DateTime? currentPeriodEnd)
    {
        var expiresAt = membershipExpiresAt ?? PaidMembershipDemoService.AddPeriod(confirmedAt, plan);
        var status = membershipState == "canceled" ? "canceled" : expiresAt <= now ? "expired" : membershipState;
        // El sandbox de Whop tampoco mueve dinero, por eso se informa como simulado.
        var mode = provider == WhopSettings.LiveProvider ? "live" : "simulated";
        return new(paymentId, email, plan, amountCents, "USD", mode, status, confirmedAt, currentPeriodEnd ?? expiresAt,
            emailStatus, supportReference, memberName);
    }

    private static string EmailStatus(bool paid, DateTime? nextAttempt, string? latest)
    {
        if (!paid)
            return "not_requested";
        return latest switch
        {
            "accepted" or "failed" or "skipped" => latest,
            "retrying" => nextAttempt.HasValue ? "retrying" : "failed",
            _ => nextAttempt.HasValue ? "pending" : "unknown",
        };
    }
}
