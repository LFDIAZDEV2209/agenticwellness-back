using System.Security.Cryptography;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Auth.Services;

public sealed record PaidOrderRequest(
    Guid OrderId, Guid CheckoutKey, string Email, string? MemberName, string Plan, string Language);

public sealed record PaidOrderCheckout(Guid OrderId, string CheckoutConfigurationId, string Environment);

public sealed record PaidOrderView(string Status, PaidActivationReceipt? Receipt = null);

/// <summary>Crea compras pendientes y consulta su resultado. Nunca activa una membresía.</summary>
public sealed class PaidOrderService(
    AuthDbContext db, PaidActivationService activations, PaidActivationLinks links, WhopClient whop, WhopSettings settings,
    PaidActivationDemoSettings checkout)
{
    /// <summary>Devuelve <c>null</c> si el correo ya está en uso o la orden pertenece a otra compra.</summary>
    public async Task<PaidOrderCheckout?> CreateAsync(PaidOrderRequest request, CancellationToken ct)
    {
        if (await activations.CheckoutEmailInUseAsync(request.Email, ct))
            return null;

        var keyHash = PaidMembershipDemoService.HashCheckoutKey(request.CheckoutKey);
        var codeHash = links.ProtectActivationCode(request.OrderId,
            PaidActivationLinks.CheckoutActivationCode(request.CheckoutKey, request.OrderId));
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO auth."PaidCheckoutOrders"
                ("OrderId", "Provider", "Email", "MemberName", "Plan", "AmountCents", "Language",
                 "CheckoutKeyHash", "ActivationCodeHash", "Status", "CreatedAt")
            VALUES ({request.OrderId}, {settings.Provider}, {request.Email}, {request.MemberName}, {request.Plan},
                {PaidActivationService.PriceCents(request.Plan)}, {request.Language}, {keyHash}, {codeHash},
                {PaidCheckoutOrder.Pending}, {DateTime.UtcNow})
            ON CONFLICT ("OrderId") DO NOTHING
            """, ct);

        var order = await db.PaidCheckoutOrders.AsNoTracking().SingleAsync(x => x.OrderId == request.OrderId, ct);
        if (!Owns(order, request.CheckoutKey) || order.Status != PaidCheckoutOrder.Pending
            || order.Provider != settings.Provider || order.Plan != request.Plan
            || !string.Equals(order.Email, request.Email, StringComparison.OrdinalIgnoreCase))
            return null;

        var checkoutId = order.CheckoutConfigurationId;
        if (checkoutId is null)
        {
            // Fuera de transacción: la clave de idempotencia cubre reintentos y peticiones simultáneas.
            checkoutId = await whop.CreateCheckoutAsync(order.OrderId, order.Plan, ReturnUrl(checkout.WebOrigin, order.Language), ct);
            await db.PaidCheckoutOrders.Where(x => x.OrderId == order.OrderId && x.CheckoutConfigurationId == null)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.CheckoutConfigurationId, checkoutId), ct);
        }
        return new(order.OrderId, checkoutId, settings.IsLive ? "production" : "sandbox");
    }

    /// <summary>
    /// Página de la membresía en el idioma de la compra. La API de Whop solo acepta https; en local el
    /// retorno lo fija el propio checkout embebido.
    /// </summary>
    internal static Uri? ReturnUrl(Uri? origin, string language) =>
        origin?.Scheme == Uri.UriSchemeHttps
            ? new Uri(origin, language == "en" ? "/membership" : "/membresia")
            : null;

    public async Task<PaidOrderView?> StatusAsync(Guid orderId, Guid checkoutKey, CancellationToken ct)
    {
        var order = await db.PaidCheckoutOrders.AsNoTracking().SingleOrDefaultAsync(x => x.OrderId == orderId, ct);
        if (order is null || !Owns(order, checkoutKey))
            return null;
        return order.Status == PaidCheckoutOrder.Paid
            ? new(order.Status, await activations.CheckoutReceiptAsync(orderId, checkoutKey, ct))
            : new(order.Status);
    }

    private static bool Owns(PaidCheckoutOrder order, Guid checkoutKey) =>
        CryptographicOperations.FixedTimeEquals(order.CheckoutKeyHash, PaidMembershipDemoService.HashCheckoutKey(checkoutKey));
}
