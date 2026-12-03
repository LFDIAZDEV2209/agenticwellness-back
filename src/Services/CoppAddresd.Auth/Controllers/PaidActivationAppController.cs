using System.ComponentModel.DataAnnotations;
using System.Net.Mail;
using System.Security.Claims;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Constants;
using CoppAddresd.Auth.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace CoppAddresd.Auth.Controllers;

[ApiController]
[Authorize]
[EnableRateLimiting("auth")]
[RequestSizeLimit(8_192)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/auth/paid-activation/demo/app")]
public sealed class PaidActivationAppController(
    PaidActivationDemoSettings settings,
    PaidActivationService activations,
    PaidActivationLinks links,
    PaidActivationSignupService signup) : ControllerBase
{
    [AllowAnonymous]
    [HttpPost("check-activation")]
    [EnableRateLimiting("paid-checkout-email")]
    public async Task<IActionResult> CheckActivation(
        CheckAppActivation request, [FromServices] PaidCheckoutEmailThrottle throttle, CancellationToken ct)
    {
        var email = request.Email?.Trim();
        if (ManualRequestError(email, throttle, "app-activation-check") is { } error)
            return error;
        var check = await activations.CheckManualActivationAsync(email!, ct);
        return ManualEligibilityError(check) ?? Ok(new { status = "eligible", check.CodeAvailable });
    }

    [AllowAnonymous]
    [HttpPost("complete-manual")]
    [EnableRateLimiting("paid-checkout-email")]
    public async Task<IActionResult> CompleteManual(
        CompleteManualSetup request, [FromServices] PaidCheckoutEmailThrottle throttle, CancellationToken ct)
    {
        var email = request.Email?.Trim();
        if (ManualRequestError(email, throttle, "app-activation-complete") is { } error)
            return error;
        var check = await activations.CheckManualActivationAsync(email!, ct);
        if (ManualEligibilityError(check) is { } ineligible)
            return ineligible;
        if (check.PaymentId is not { } paymentId || !check.CodeAvailable)
            return BadRequest(new { code = "invalid_activation_code" });
        var result = await signup.CompleteManualAccountAsync(paymentId, email!, request.Code,
            request.FirstName, request.LastName, request.Password, ct);
        return result.ErrorCode switch
        {
            "sign_in_required" =>
                Conflict(new { code = "activation_already_registered" }),
            "activation_paid_membership_not_found" =>
                NotFound(new { code = "activation_paid_membership_not_found" }),
            _ => SignupResponse(result),
        };
    }

    private IActionResult? ManualRequestError(string? email, PaidCheckoutEmailThrottle throttle, string action)
    {
        if (email is null || email.Length > 254
            || !MailAddress.TryCreate(email, out var address) || address.Address != email)
            return BadRequest(new { code = "invalid_activation_email" });
        if (settings.WebOrigin is null || !settings.AllowsRecipient(email))
            return StatusCode(503, new { code = "activation_unavailable" });
        return throttle.TryAcquire(action, email) ? null : StatusCode(429, new { code = "activation_rate_limited" });
    }

    private IActionResult? ManualEligibilityError(PaidManualActivation check) => check.Status switch
    {
        "registered" => Conflict(new { code = "activation_already_registered" }),
        "no_membership" => NotFound(new { code = "activation_paid_membership_not_found" }),
        _ => null,
    };

    [AllowAnonymous]
    [HttpPost("prepare")]
    public async Task<IActionResult> Prepare(PaidActivationWelcomeLink request, CancellationToken ct)
    {
        if (settings.WebOrigin is null || !settings.NativeSetupEnabled)
            return NotFound();

        var proof = await activations.PrepareAppAsync(request.PaymentId, request.Token, ct);
        if (proof is null || await signup.GetAppSetupAsync(proof, ct) is not { } view)
            return InvalidLink();
        if (view.Status == "setup_required" && (view.Documents?.Count != 2
            || view.Documents.Any(document => string.IsNullOrWhiteSpace(document.Content))))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { code = "consent_unavailable" });

        var setupTicket = links.IssueAppSetup(proof);
        return view.Documents is null
            ? Ok(new { view.Status, view.Email, setupTicket })
            : Ok(new { view.Status, view.Email, view.Documents, setupTicket });
    }

    [AllowAnonymous]
    [HttpPost("prepare-account")]
    public async Task<IActionResult> PrepareAccount(PaidActivationWelcomeLink request, CancellationToken ct)
    {
        if (settings.WebOrigin is null)
            return NotFound();
        var proof = await activations.PrepareAppAsync(request.PaymentId, request.Token, ct);
        if (proof is null || await signup.GetAppAccountSetupAsync(proof, ct) is not { } view)
            return InvalidLink();
        return Ok(new { view.Status, view.Email, setupTicket = links.IssueAppSetup(proof) });
    }

    [AllowAnonymous]
    [HttpPost("complete")]
    public async Task<IActionResult> Complete(CompleteAppSetup request, CancellationToken ct)
    {
        if (settings.WebOrigin is null || !settings.NativeSetupEnabled)
            return NotFound();
        if (links.ReadAppSetup(request.SetupTicket) is not { } proof)
            return InvalidLink();

        var userAgent = Request.Headers.UserAgent.ToString();
        var result = await signup.CompleteAppAsync(proof, new(
                request.FirstName, request.LastName, request.EmergencyName, request.EmergencyPhone,
                request.Password, request.VersionIds),
            HttpContext.Connection.RemoteIpAddress?.ToString(),
            userAgent[..Math.Min(512, userAgent.Length)], ct);
        return SignupResponse(result);
    }

    [AllowAnonymous]
    [HttpPost("complete-account")]
    public async Task<IActionResult> CompleteAccount(CompleteAppAccountSetup request, CancellationToken ct)
    {
        if (settings.WebOrigin is null)
            return NotFound();
        if (links.ReadAppSetup(request.SetupTicket) is not { } proof)
            return InvalidLink();
        return SignupResponse(await signup.CompleteAppAccountAsync(
            proof, request.FirstName, request.LastName, request.Password, ct));
    }

    private IActionResult SignupResponse(PaidSignupResult result) =>
        result.ErrorCode switch
        {
            null => Ok(new { status = "linked" }),
            "document_version_changed" or "sign_in_required" => Conflict(new { code = result.ErrorCode }),
            "consent_unavailable" or "journey_unavailable" => StatusCode(503, new { code = result.ErrorCode }),
            _ => BadRequest(new { code = result.ErrorCode }),
        };

    [HttpPost("redeem")]
    public async Task<IActionResult> Redeem(AppSetupTicket request, CancellationToken ct)
    {
        if (settings.WebOrigin is null)
            return NotFound();
        if (!User.HasClaim("aud", ApplicationCodes.App))
            return Forbid();
        if (links.ReadAppSetup(request.SetupTicket) is not { } proof)
            return InvalidLink();
        var result = await activations.RedeemAppAsync(proof, User, ct);
        return result.State == PaidActivationState.Linked ? Ok(new { status = "linked" }) : InvalidLink();
    }

    [HttpGet("status")]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        if (settings.WebOrigin is null)
            return NotFound();
        if (!User.HasClaim("aud", ApplicationCodes.App)
            || !Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor))
            return Forbid();

        var hasPaidJourney = await activations.HasLinkedPaidJourneyAsync(actor, ct);
        return Ok(new { hasPaidJourney });
    }

    private BadRequestObjectResult InvalidLink() => BadRequest(new { code = "invalid_activation_link" });

    public sealed record AppSetupTicket([Required, MaxLength(2048)] string SetupTicket);
    public sealed record CheckAppActivation(string? Email);
    public sealed record CompleteManualSetup(
        string? Email,
        [Required, MaxLength(16)] string Code,
        [Required, MaxLength(100)] string FirstName,
        [Required, MaxLength(100)] string LastName,
        [Required, MaxLength(128)] string Password);

    public sealed record CompleteAppAccountSetup(
        [Required, MaxLength(2048)] string SetupTicket,
        [Required, MaxLength(100)] string FirstName,
        [Required, MaxLength(100)] string LastName,
        [Required, MaxLength(128)] string Password);

    public sealed record CompleteAppSetup(
        [Required, MaxLength(2048)] string SetupTicket,
        [Required, MaxLength(100)] string FirstName,
        [Required, MaxLength(100)] string LastName,
        [Required, MaxLength(100)] string EmergencyName,
        [Required, MaxLength(24)] string EmergencyPhone,
        [Required, MaxLength(128)] string Password,
        [Required, MaxLength(2)] Guid[] VersionIds);
}
