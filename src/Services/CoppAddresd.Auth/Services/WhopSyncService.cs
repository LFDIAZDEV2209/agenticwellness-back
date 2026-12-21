using System.Net;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using CoppAddresd.Auth.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Auth.Services;

/// <summary>
/// Refleja en Auth el estado de pagos y membresías leído de la API de Whop. Los avisos y la
/// conciliación llegan aquí; repetirlos o recibirlos en otro orden no cambia el resultado.
/// </summary>
public sealed class WhopSyncService(
    AuthDbContext db, WhopClient whop, WhopSettings settings, PaidActivationService activations,
    IEmailSender email, ILogger<WhopSyncService> logger)
{
    /// <summary>Margen tras un impago, aprobado con la membresía por correo.</summary>
    internal static readonly TimeSpan Grace = TimeSpan.FromDays(7);

    public async Task<string> ProcessAsync(string type, string resourceId, CancellationToken ct)
    {
        if (type.StartsWith("membership.", StringComparison.Ordinal))
            return await SyncMembershipAsync(resourceId, ct);

        if (type == "dispute.created")
            logger.LogError("Disputa abierta en Whop para el pago {PaymentId}. Requiere respuesta.", resourceId);
        var outcome = await SyncPaymentAsync(resourceId, ct);
        if (type is "payment.failed" or "payment.requires_action")
            await NotifyRenewalProblemAsync(resourceId, ct);
        return outcome;
    }

    public async Task<string> SyncPaymentAsync(string paymentId, CancellationToken ct)
    {
        if (await whop.GetPaymentAsync(paymentId, ct) is not { } payment || payment.AccountId != settings.AccountId)
            return "ignored";

        if (payment.MembershipId is { } membershipId && await ActivationIdAsync(membershipId, ct) is { } activationId)
        {
            await ApplyPaymentAsync(activationId, payment, ct);
            return await SyncMembershipAsync(membershipId, ct);
        }
        return payment.OrderId is { } orderId ? await FulfillAsync(orderId, payment, ct) : "ignored";
    }

    public async Task<string> SyncMembershipAsync(string membershipId, CancellationToken ct)
    {
        if (await ActivationIdAsync(membershipId, ct) is not { } activationId
            || await whop.GetMembershipAsync(membershipId, ct) is not { } membership)
            return "ignored";

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await LockActivationAsync(activationId, ct);
        if (row is null)
            return "ignored";

        var now = DateTime.UtcNow;
        row.ProviderSyncedAt = now;
        // Una lectura anterior no debe pisar otra más reciente hecha por otra réplica.
        if (row.ProviderUpdatedAt is null || membership.UpdatedAt.UtcDateTime >= row.ProviderUpdatedAt)
        {
            row.ProviderUpdatedAt = membership.UpdatedAt.UtcDateTime;
            ApplyMembership(row, membership, now);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return "applied";
    }

    private async Task<string> FulfillAsync(Guid orderId, WhopPayment payment, CancellationToken ct)
    {
        var order = await db.PaidCheckoutOrders.AsNoTracking().SingleOrDefaultAsync(x => x.OrderId == orderId, ct);
        if (order is null || order.Provider != settings.Provider || order.Status == PaidCheckoutOrder.Review)
            return "ignored";
        if (!payment.IsPaid)
            return "unpaid";

        // Un pago real que no cuadra nunca se pierde en silencio: queda para revisión.
        var mismatch = Mismatch(order, payment);
        var membership = mismatch is null ? await whop.GetMembershipAsync(payment.MembershipId!, ct) : null;
        if (mismatch is null && membership?.CurrentPeriodEnd is null)
            mismatch = "membership";
        if (mismatch is not null)
            return await ReviewAsync(orderId, payment.Id, mismatch, ct);

        if (!await ActivateAsync(order, payment, membership!, ct))
            return await ReviewAsync(orderId, payment.Id, "duplicate", ct);
        return "applied";
    }

    private string? Mismatch(PaidCheckoutOrder order, WhopPayment payment) =>
        payment.VariantId != settings.VariantFor(order.Plan) ? "variant"
        : payment.Subtotal?.UsdCents() != order.AmountCents ? "amount"
        : payment.Total?.UsdCents() is null ? "currency"
        : payment.IsFullyRefunded ? "refunded"
        : payment.MembershipId is null ? "membership"
        : null;

    /// <summary>Devuelve <c>false</c> si la orden o el correo ya tienen una membresía: es un segundo cobro.</summary>
    private async Task<bool> ActivateAsync(
        PaidCheckoutOrder order, WhopPayment payment, WhopMembership membership, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await activations.LockCheckoutAsync(order.OrderId, order.Email, ct);
        var existing = await db.PaidActivations.AsNoTracking()
            .Where(x => x.PaymentId == order.OrderId).Select(x => x.ProviderMembershipId).SingleOrDefaultAsync(ct);
        if (existing is not null)
            // Otra réplica pudo procesar el mismo pago mientras se esperaba el bloqueo.
            return existing == membership.Id;
        if ((await activations.CheckoutStateAsync(order.Email, ct)).Status != "eligible")
            return false;

        var now = DateTime.UtcNow;
        var row = new PaidActivation
        {
            PaymentId = order.OrderId,
            Provider = order.Provider,
            ProviderPaymentId = payment.Id,
            ProviderMembershipId = membership.Id,
            ProviderUpdatedAt = membership.UpdatedAt.UtcDateTime,
            ProviderSyncedAt = now,
            Email = order.Email,
            MemberName = order.MemberName,
            Plan = order.Plan,
            AmountCents = payment.Total!.UsdCents()!.Value,
            Language = order.Language,
            ConfirmedAt = payment.PaidAt?.UtcDateTime ?? now,
            LastEmailRequestedAt = now,
            NextEmailAttemptAt = now,
            EmailRevision = 1,
            MembershipPaid = true,
            MembershipState = "active",
            CurrentPeriodEnd = membership.CurrentPeriodEnd!.Value.UtcDateTime,
            MembershipExpiresAt = AccessEnd(membership),
            CheckoutKeyHash = order.CheckoutKeyHash,
            ActivationCodeHash = order.ActivationCodeHash,
            ActivationCodeExpiresAt = now.Add(PaidActivationService.ActivationCodeLifetime),
        };
        db.PaidActivations.Add(row);
        // El estado leído puede ser ya una cancelación inmediata.
        ApplyMembership(row, membership, now);
        await db.SaveChangesAsync(ct);
        await db.PaidCheckoutOrders.Where(x => x.OrderId == order.OrderId).ExecuteUpdateAsync(set => set
            .SetProperty(x => x.Status, PaidCheckoutOrder.Paid)
            .SetProperty(x => x.ProviderPaymentId, payment.Id)
            .SetProperty(x => x.CompletedAt, now), ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private async Task ApplyPaymentAsync(Guid activationId, WhopPayment payment, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await LockActivationAsync(activationId, ct);
        if (row is null)
            return;

        var now = DateTime.UtcNow;
        if (payment.IsFullyRefunded)
        {
            // Solo el último cobro sostiene el acceso vigente; reembolsar uno anterior no lo cierra.
            if (payment.Id == row.ProviderPaymentId && row.ProviderRefundedPaymentId != payment.Id)
            {
                row.ProviderRefundedPaymentId = payment.Id;
                Close(row, "canceled", now);
                Record(row, "refund", payment.RefundedAmount?.UsdCents() ?? 0, now);
            }
        }
        else if (IsNewRenewal(row, payment))
        {
            row.ProviderPaymentId = payment.Id;
            row.LastRenewedAt = payment.PaidAt!.Value.UtcDateTime;
            Record(row, "renew", payment.Total?.UsdCents() ?? 0, now);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static bool IsNewRenewal(PaidActivation row, WhopPayment payment) =>
        payment.IsPaid && payment.Id != row.ProviderPaymentId
        && payment.BillingReason is "subscription_cycle" or "subscription" or "subscription_update"
        && payment.PaidAt?.UtcDateTime > (row.LastRenewedAt ?? row.ConfirmedAt);

    private void ApplyMembership(PaidActivation row, WhopMembership membership, DateTime now)
    {
        // Tras un reembolso total el acceso sigue cerrado hasta que haya un cobro nuevo.
        if (row.ProviderRefundedPaymentId is { } refunded && refunded == row.ProviderPaymentId)
            return;

        switch (membership.Status)
        {
            case "active" or "trialing" when membership.CurrentPeriodEnd is { } periodEnd:
                row.MembershipState = "active";
                row.CurrentPeriodEnd = periodEnd.UtcDateTime;
                row.MembershipExpiresAt = AccessEnd(membership);
                break;
            case "canceled" when row.MembershipState != "canceled":
                Close(row, "canceled", now);
                Record(row, "cancel", 0, now);
                break;
            case "expired" when row.MembershipState == "active":
                Close(row, "expired", now);
                Record(row, "expire", 0, now);
                break;
            // past_due y unresolved conservan la vigencia guardada, que ya incluye la gracia.
        }
    }

    private static DateTime AccessEnd(WhopMembership membership) =>
        membership.CurrentPeriodEnd!.Value.UtcDateTime + (membership.CancelAtPeriodEnd ? TimeSpan.Zero : Grace);

    private static void Close(PaidActivation row, string state, DateTime now)
    {
        row.MembershipState = state;
        if (row.MembershipExpiresAt is null || row.MembershipExpiresAt > now)
            row.MembershipExpiresAt = now;
        row.NextEmailAttemptAt = null;
        row.EmailLeaseUntil = null;
    }

    private void Record(PaidActivation row, string kind, int amountCents, DateTime now)
    {
        row.MembershipRevision++;
        db.PaidMembershipDemoEvents.Add(new()
        {
            PaymentId = row.PaymentId,
            EventId = Guid.NewGuid(),
            Revision = row.MembershipRevision,
            Kind = kind,
            AmountCents = amountCents,
            OccurredAt = now,
        });
    }

    private async Task<string> ReviewAsync(Guid orderId, string paymentId, string reason, CancellationToken ct)
    {
        // Un segundo cobro no degrada una orden ya pagada: el cliente conserva su recibo.
        await db.PaidCheckoutOrders.Where(x => x.OrderId == orderId).ExecuteUpdateAsync(set => set
            .SetProperty(x => x.Status, x => x.Status == PaidCheckoutOrder.Paid ? x.Status : PaidCheckoutOrder.Review)
            .SetProperty(x => x.ReviewReason, reason), ct);
        logger.LogError("Pago {PaymentId} de la orden {OrderId} sin activar ({Reason}). Requiere revisión manual.",
            paymentId, orderId, reason);
        return "review";
    }

    private async Task NotifyRenewalProblemAsync(string paymentId, CancellationToken ct)
    {
        // El primer pago fallido ya se explica en pantalla; por correo solo se avisan renovaciones.
        if (await whop.GetPaymentAsync(paymentId, ct) is not
            { IsPaid: false, BillingReason: "subscription_cycle", MembershipId: { } membershipId } payment
            || await ActivationIdAsync(membershipId, ct) is not { } activationId)
            return;

        var member = await db.PaidActivations.AsNoTracking().Where(x => x.PaymentId == activationId)
            .Select(x => new { x.Email, x.Language, x.SupportReference }).SingleAsync(ct);
        var english = member.Language == "en";
        var text = english
            ? $"We couldn't process your membership renewal. Support reference: {member.SupportReference}."
            : $"No pudimos cobrar la renovación de tu membresía. Referencia de soporte: {member.SupportReference}.";
        var html = $"<p>{WebUtility.HtmlEncode(text)}</p>";
        if (TransactionalEmailTemplate.HttpsUrl(payment.RecoveryUrl) is { } url)
        {
            var label = english ? "Verify the payment" : "Verificar el pago";
            html += $"<p><a href=\"{WebUtility.HtmlEncode(url)}\">{label}</a></p>";
            text += $"\n\n{label}: {url}";
        }
        await email.SendAsync(new(member.Email,
            english ? "Your membership renewal needs attention" : "La renovación de tu membresía necesita atención",
            html, text), ct);
    }

    private Task<Guid?> ActivationIdAsync(string membershipId, CancellationToken ct) =>
        db.PaidActivations.AsNoTracking()
            .Where(x => x.ProviderMembershipId == membershipId && x.Provider == settings.Provider)
            .Select(x => (Guid?)x.PaymentId).SingleOrDefaultAsync(ct);

    private async Task<PaidActivation?> LockActivationAsync(Guid id, CancellationToken ct)
    {
        // El worker reutiliza el contexto: la fila bloqueada debe leerse de la base.
        db.ChangeTracker.Clear();
        var row = await db.PaidActivations
            .FromSqlInterpolated($"""SELECT * FROM auth."PaidActivations" WHERE "PaymentId" = {id} FOR UPDATE""")
            .SingleOrDefaultAsync(ct);
        return row?.MembershipState == PaidActivation.DeletedState ? null : row;
    }
}
