using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Mail;
using System.Threading.RateLimiting;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Interfaces;
using CoppAddresd.Auth.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace CoppAddresd.Auth.Controllers;

[ApiController]
[AllowAnonymous]
[EnableRateLimiting("auth")]
[RequestSizeLimit(8_192)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/auth/paid-activation/demo/checkout")]
public sealed class PaidCheckoutController(
    PaidActivationDemoSettings settings,
    PaidActivationLinks links,
    PaidActivationService activations,
    PaidCheckoutEmailThrottle throttle,
    IEmailSender sender,
    ILogger<PaidCheckoutController> logger) : ControllerBase
{
    [HttpPost("availability")]
    [EnableRateLimiting("paid-checkout-availability")]
    public async Task<IActionResult> Availability(AvailabilityRequest request, CancellationToken ct)
    {
        if (!CheckoutAllowed()) return NotFound();
        var email = request.Email.Trim();
        if (!MailAddress.TryCreate(email, out var address) || address.Address != email)
            return BadRequest(new { code = "invalid_checkout_email" });
        if (!settings.AllowsRecipient(email))
            return StatusCode(403, new { code = "demo_recipient_not_enabled" });

        // One response for any existing account or active payment. No emails are sent here.
        if (await activations.CheckoutEmailInUseAsync(email, ct))
            return Ok(new { inUse = true });
        return Ok(new { inUse = false, availabilityToken = links.IssueCheckoutAvailability(email) });
    }

    [HttpPost("start")]
    [EnableRateLimiting("paid-checkout-email")]
    public async Task<IActionResult> Start(StartRequest request, CancellationToken ct)
    {
        if (!CheckoutAllowed()) return NotFound();
        var email = request.Email.Trim();
        if (!MailAddress.TryCreate(email, out var address) || address.Address != email
            || request.Language is not ("es" or "en"))
            return BadRequest(new { code = "invalid_checkout_email" });

        // Neither this endpoint nor its generic mail classifies the account.
        if (!throttle.TryAcquire("verify", email)) return RateLimited();
        if (!settings.AllowsRecipient(email)) return Accepted();
        var link = links.IssueCheckoutVerification(email, request.Language);
        var en = request.Language == "en";
        return await SendAsync(email, en ? "Verify your membership email" : "Verifica tu correo de membresía",
            en ? "Verify your email to continue with your membership." : "Verifica tu correo para continuar con tu membresía.",
            en ? "Continue on the website" : "Continuar en la web", link, ct);
    }

    [HttpPost("status")]
    public async Task<IActionResult> Status(VerificationRequest request, CancellationToken ct)
    {
        if (!CheckoutAllowed()) return NotFound();
        if (ReadIdentity(request.VerificationToken) is not { } identity) return InvalidVerification();
        var state = await activations.CheckoutStateAsync(identity.Email, ct);
        return Ok(new { state.Status, identity.Email });
    }

    [HttpPost("recover")]
    [EnableRateLimiting("paid-checkout-email")]
    public async Task<IActionResult> Recover(VerificationRequest request, CancellationToken ct)
    {
        if (!CheckoutAllowed()) return NotFound();
        if (ReadIdentity(request.VerificationToken) is not { } identity) return InvalidVerification();
        var state = await activations.CheckoutStateAsync(identity.Email, ct);
        if (state.Status == "eligible") return Conflict(new { code = "checkout_state_changed" });
        if (!throttle.TryAcquire("recover", identity.Email)) return RateLimited();
        if (state.PendingPaymentId is { } paymentId)
            return await activations.ResendFromErpAsync(paymentId, ct) switch
            {
                PaidWelcomeResendOutcome.Queued => Accepted(),
                PaidWelcomeResendOutcome.NotEligible => Conflict(new { code = "checkout_state_changed" }),
                _ => Conflict(new { code = "checkout_state_changed" }),
            };

        var en = identity.Language == "en";
        return await SendAsync(identity.Email, en ? "Access your existing membership" : "Accede a tu membresía",
            en ? "Your membership is already active. Open the Agentic Wellness app and sign in with this email. If you need a new password, choose Forgot your password? on the sign-in screen. You do not need to pay again."
                : "Tu membresía ya está activa. Abre la app de Agentic Wellness e inicia sesión con este correo. Si necesitas una contraseña nueva, elige ¿Olvidaste tu contraseña? en la pantalla de inicio de sesión. No necesitas pagar de nuevo.",
            null, null, ct);
    }

    private bool CheckoutAllowed() => settings.AllowsPublicCheckout(Request.Headers.Origin.ToString());
    private PaidCheckoutIdentity? ReadIdentity(string token) => links.ReadCheckoutVerification(token) is { } identity
        && settings.AllowsRecipient(identity.Email) ? identity : null;
    private BadRequestObjectResult InvalidVerification() => BadRequest(new { code = "invalid_checkout_verification" });
    private ObjectResult RateLimited() => StatusCode(429, new { code = "checkout_email_rate_limited" });

    private async Task<IActionResult> SendAsync(string email, string subject, string text,
        string? linkLabel, string? link, CancellationToken ct)
    {
        var html = $"<p>{WebUtility.HtmlEncode(text)}</p>";
        if (link is not null)
            html += $"<p><a href=\"{WebUtility.HtmlEncode(link)}\">{WebUtility.HtmlEncode(linkLabel)}</a></p>";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await sender.SendAsync(new(email, subject, html, link is null ? text : $"{text}\n\n{link}"), timeout.Token);
            return Accepted();
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Checkout email could not be sent ({ErrorType}).", error.GetType().Name);
            return StatusCode(503, new { code = "checkout_email_unavailable" });
        }
    }

    public sealed record StartRequest([Required, MaxLength(254)] string Email, [Required, MaxLength(2)] string Language);
    public sealed record AvailabilityRequest([Required, MaxLength(254)] string Email);
    public sealed record VerificationRequest([Required, MaxLength(2048)] string VerificationToken);
}

public sealed class PaidCheckoutEmailThrottle : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limit = PartitionedRateLimiter.Create<string, string>(key =>
        RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 2,
            Window = TimeSpan.FromMinutes(5),
            QueueLimit = 0,
            AutoReplenishment = true,
        }));

    public bool TryAcquire(string action, string email)
    {
        using var lease = _limit.AttemptAcquire($"{action}:{email.ToUpperInvariant()}");
        return lease.IsAcquired;
    }

    public void Dispose() => _limit.Dispose();
}
