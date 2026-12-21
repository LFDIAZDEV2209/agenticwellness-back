using System.ComponentModel.DataAnnotations;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace CoppAddresd.Auth.Controllers;

/// <summary>Compras reales de la web pública. El cobro ocurre en Whop.</summary>
[ApiController]
[AllowAnonymous]
[RequestSizeLimit(8_192)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/auth/paid-activation/checkout/orders")]
public sealed class PaidOrdersController(
    PaidActivationDemoSettings checkout, WhopSettings whop, PaidActivationLinks links,
    PaidOrderService orders, ILogger<PaidOrdersController> logger) : ControllerBase
{
    [HttpPost]
    [EnableRateLimiting("paid-orders")]
    public async Task<IActionResult> Create(CreateOrder request, CancellationToken ct)
    {
        if (!whop.AcceptsOrders || !checkout.AllowsCheckoutOrigin(Request.Headers.Origin.ToString()))
            return NotFound();

        var memberName = request.MemberName.Trim();
        if (request.OrderId == Guid.Empty || request.CheckoutKey == Guid.Empty
            || memberName.Length < 2 || memberName.Any(char.IsControl)
            || request.Plan is not ("monthly" or "annual") || request.Language is not ("es" or "en"))
            return BadRequest(new { code = "invalid_order" });
        if (links.ReadCheckoutAvailability(request.AvailabilityToken) is not { } availability
            || !string.Equals(request.Email.Trim(), availability.Email, StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { code = "invalid_checkout_availability" });
        if (!checkout.AllowsRecipient(availability.Email))
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "demo_recipient_not_enabled" });

        try
        {
            var created = await orders.CreateAsync(new(request.OrderId, request.CheckoutKey, availability.Email,
                memberName, request.Plan, request.Language), ct);
            return created is null ? Conflict(new { code = "checkout_email_in_use" }) : Ok(created);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogError("Whop no pudo preparar el checkout de la orden {OrderId} ({ErrorType}, {Status}).",
                request.OrderId, error.GetType().Name, (error as HttpRequestException)?.StatusCode);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { code = "payment_provider_unavailable" });
        }
    }

    /// <summary>Disponible aunque se pausen las compras nuevas, para quien ya pagó.</summary>
    [HttpPost("status")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Status(OrderStatus request, CancellationToken ct)
    {
        if (!whop.IsConfigured || !checkout.AllowsCheckoutOrigin(Request.Headers.Origin.ToString()))
            return NotFound();
        return await orders.StatusAsync(request.OrderId, request.CheckoutKey, ct) is { } view ? Ok(view) : NotFound();
    }

    public sealed record CreateOrder(
        Guid OrderId, Guid CheckoutKey,
        [Required, MaxLength(254)] string Email,
        [Required, MaxLength(120)] string MemberName,
        [Required, MaxLength(7)] string Plan,
        [Required, MaxLength(2)] string Language,
        [Required, MaxLength(2048)] string AvailabilityToken);

    public sealed record OrderStatus(Guid OrderId, Guid CheckoutKey);
}
