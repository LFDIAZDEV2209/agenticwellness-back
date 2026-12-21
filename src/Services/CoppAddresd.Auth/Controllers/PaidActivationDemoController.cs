using System.ComponentModel.DataAnnotations;
using System.Net.Mail;
using CoppAddresd.Auth.Configuration;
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
[Route("api/auth/paid-activation/demo")]
public sealed class PaidActivationDemoController(
    PaidActivationDemoSettings settings,
    PaidActivationService activations,
    PaidActivationLinks links,
    PaidActivationSignupService signup,
    PaidMembershipDemoService memberships) : ControllerBase
{
    private const string SetupCookie = "copp_paid_setup_demo";

    [HttpPost("confirm")]
    public async Task<IActionResult> Confirm(ConfirmPayment request, CancellationToken ct)
    {
        if (settings.WebOrigin is null
            || !settings.AllowsCheckoutCode(Request.Headers["X-Wellness-Checkout-Test"].ToString()))
            return NotFound();

        return await ConfirmCore(request, publicCheckout: false, ct);
    }

    [HttpPost("confirm-public")]
    [EnableRateLimiting("paid-public-demo")]
    public async Task<IActionResult> ConfirmPublic(ConfirmPayment request, CancellationToken ct)
    {
        if (!settings.AllowsPublicCheckout(Request.Headers.Origin.ToString()))
            return NotFound();

        return await ConfirmCore(request, publicCheckout: true, ct);
    }

    private async Task<IActionResult> ConfirmCore(ConfirmPayment request, bool publicCheckout, CancellationToken ct)
    {
        var email = request.Email.Trim();
        var memberName = string.IsNullOrWhiteSpace(request.MemberName) ? null : request.MemberName.Trim();
        if (request.PaymentId == Guid.Empty || request.CheckoutKey == Guid.Empty
            || (settings.IsProductionTest || publicCheckout) && request.Trial
            || (request.Trial || settings.RequiresCheckoutKey || publicCheckout) && request.CheckoutKey is null
            || !MailAddress.TryCreate(email, out var parsed)
            || parsed.Address != email
            || memberName is not null && (memberName.Length < 2 || memberName.Any(char.IsControl))
            || request.Plan is not ("monthly" or "annual")
            || request.Language is not ("es" or "en"))
        {
            return BadRequest(new { code = "invalid_simulated_payment" });
        }
        if (!settings.AllowsRecipient(email))
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "demo_recipient_not_enabled" });

        if (publicCheckout)
        {
            var usesAvailability = request.AvailabilityToken is not null;
            if (usesAvailability)
            {
                if (request.VerificationToken is not null
                    || links.ReadCheckoutAvailability(request.AvailabilityToken) is not { } availability
                    || !string.Equals(email, availability.Email, StringComparison.OrdinalIgnoreCase))
                    return BadRequest(new { code = "invalid_checkout_availability" });
                email = availability.Email;
            }
            else
            {
                if (links.ReadCheckoutVerification(request.VerificationToken) is not { } identity
                    || !string.Equals(email, identity.Email, StringComparison.OrdinalIgnoreCase))
                    return BadRequest(new { code = "invalid_checkout_verification" });
                email = identity.Email;
            }
            var receipt = await activations.ConfirmPublicAsync(
                request.PaymentId, email, memberName, request.Plan, request.Language, request.CheckoutKey!.Value,
                requireUnusedEmail: usesAvailability, ct);
            return receipt is null
                ? Conflict(new { code = usesAvailability ? "checkout_email_in_use" : "checkout_payment_conflict" })
                : Accepted(receipt);
        }

        var simulatedReceipt = await activations.ConfirmAsync(
            request.PaymentId, email, memberName, request.Plan, request.Language, request.Trial, request.CheckoutKey, ct);
        return simulatedReceipt is null
            ? Conflict(new { code = "checkout_payment_conflict" })
            : Accepted(simulatedReceipt);
    }

    [HttpGet("receipt/{paymentId:guid}")]
    public async Task<IActionResult> Receipt(Guid paymentId, CancellationToken ct)
    {
        if (settings.WebOrigin is null)
            return NotFound();
        var receipt = await activations.ReceiptAsync(paymentId, ct);
        return receipt is null ? NotFound() : Ok(receipt);
    }

    [HttpPost("membership-events")]
    public async Task<IActionResult> MembershipEvents(MembershipEvent request, CancellationToken ct)
    {
        if (settings.WebOrigin is null || settings.RealPayments)
            return NotFound();
        if (!IsWebRequest())
            return Forbid();
        if (request.PaymentId == Guid.Empty || request.EventId == Guid.Empty || request.CheckoutKey == Guid.Empty
            || request.ExpectedRevision < 0 || request.Kind is not ("activate" or "renew" or "expire" or "cancel"))
            return BadRequest(new { code = "invalid_demo_membership_event" });

        var result = await memberships.ApplyAsync(request.PaymentId, request.EventId, request.CheckoutKey,
            request.ExpectedRevision, request.Kind, ct);
        if (result.Conflict)
            return Conflict(new { code = "demo_membership_conflict" });
        return result.Receipt is null ? NotFound() : Ok(result.Receipt);
    }

    [HttpPost("resend")]
    public async Task<IActionResult> Resend(ActivationReceipt request, CancellationToken ct)
    {
        if (settings.WebOrigin is null)
            return NotFound();
        if (request.PaymentId == Guid.Empty || request.CheckoutKey == Guid.Empty
            || settings.RequiresCheckoutKey && request.CheckoutKey is null)
            return BadRequest();

        await activations.ResendAsync(request.PaymentId, request.CheckoutKey, ct);
        return Accepted();
    }

    [HttpPost("prepare")]
    public async Task<IActionResult> Prepare(PaidActivationWelcomeLink request, CancellationToken ct)
    {
        if (settings.WebOrigin is null || settings.PublicLinkOrigin is not null)
            return NotFound();
        if (!IsWebRequest())
            return Forbid();

        var proof = await activations.PrepareAsync(request.PaymentId, request.Token, ct);
        if (proof is null)
            return BadRequest(new { code = "invalid_activation_link" });
        Response.Cookies.Append(SetupCookie, links.IssueSetup(proof), new CookieOptions
        {
            HttpOnly = true,
            Secure = settings.WebOrigin.Scheme == "https",
            SameSite = SameSiteMode.Strict,
            Path = "/api/auth/paid-activation/demo",
            Expires = proof.ExpiresAt
        });
        return NoContent();
    }

    [HttpGet("setup")]
    public async Task<IActionResult> Setup(CancellationToken ct)
    {
        if (settings.WebOrigin is null || settings.PublicLinkOrigin is not null || ReadSetup() is not { } proof)
            return NotFound();
        var view = await signup.GetAsync(proof, ct);
        if (view?.Status == "setup_required" && view.Documents?.Count != 2)
            return StatusCode(503, new { code = "consent_unavailable" });
        return view is null ? NotFound() : Ok(view);
    }

    [HttpPost("redeem")]
    public async Task<IActionResult> Redeem(RedeemWelcomeLink request, CancellationToken ct)
    {
        if (settings.WebOrigin is null || settings.PublicLinkOrigin is not null)
            return NotFound();

        var proof = request.Token is null ? ReadSetup() : null;
        if (proof is not null && !IsWebRequest())
            return Forbid();
        var result = await activations.RedeemAsync(request.PaymentId, request.Token, proof, User, ct);
        return result.State switch
        {
            PaidActivationState.SignInRequired => Conflict(new { code = "sign_in_required", result.Email }),
            PaidActivationState.SetupRequired => Ok(new { status = "setup_required" }),
            PaidActivationState.Linked => Ok(new { status = "linked", appUrl = settings.AppUrl }),
            _ => BadRequest(new { code = "invalid_activation_link" }),
        };
    }

    [HttpPost("complete")]
    public async Task<IActionResult> Complete(CompleteSetup request, CancellationToken ct)
    {
        if (settings.WebOrigin is null || settings.PublicLinkOrigin is not null || ReadSetup() is not { } proof)
            return NotFound();
        if (!IsWebRequest())
            return Forbid();

        var userAgent = Request.Headers.UserAgent.ToString();
        var result = await signup.CompleteAsync(proof, new(
                request.FirstName, request.LastName, request.EmergencyName, request.EmergencyPhone,
                request.Password, request.VersionIds),
            HttpContext.Connection.RemoteIpAddress?.ToString(),
            userAgent[..Math.Min(512, userAgent.Length)],
            ct);
        return result.ErrorCode switch
        {
            null => Ok(result.View),
            "document_version_changed" or "sign_in_required" => Conflict(new { code = result.ErrorCode }),
            "consent_unavailable" or "journey_unavailable" => StatusCode(503, new { code = result.ErrorCode }),
            _ => BadRequest(new { code = result.ErrorCode })
        };
    }

    private PaidSetupProof? ReadSetup() => links.ReadSetup(Request.Cookies[SetupCookie]);

    private bool IsWebRequest() => !Request.Headers.TryGetValue("Origin", out var origin)
        || string.Equals(origin.ToString(), settings.WebOrigin!.GetLeftPart(UriPartial.Authority),
            StringComparison.OrdinalIgnoreCase);

    public sealed record ConfirmPayment(
        Guid PaymentId,
        [Required, MaxLength(254)] string Email,
        [Required, MaxLength(7)] string Plan,
        [Required, MaxLength(2)] string Language,
        bool Trial = false,
        Guid? CheckoutKey = null,
        [MaxLength(120)] string? MemberName = null,
        [MaxLength(2048)] string? VerificationToken = null,
        [MaxLength(2048)] string? AvailabilityToken = null);

    public sealed record MembershipEvent(Guid PaymentId, Guid EventId, Guid CheckoutKey,
        int ExpectedRevision, [Required, MaxLength(8)] string Kind);

    public sealed record ActivationReceipt(Guid PaymentId, Guid? CheckoutKey = null);

    public sealed record RedeemWelcomeLink(Guid PaymentId, [MaxLength(2048)] string? Token);
    public sealed record CompleteSetup(
        [Required, MaxLength(100)] string FirstName,
        [Required, MaxLength(100)] string LastName,
        [Required, MaxLength(100)] string EmergencyName,
        [Required, MaxLength(24)] string EmergencyPhone,
        [Required, MaxLength(128)] string Password,
        [Required, MaxLength(2)] Guid[] VersionIds);
}

public sealed record PaidActivationWelcomeLink(Guid PaymentId, [Required, MaxLength(2048)] string Token);
