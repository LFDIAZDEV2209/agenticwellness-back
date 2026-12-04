using CoppAddresd.Api.Context;
using CoppAddresd.Application.Features.LegalDocuments;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Api.Controllers;

[ApiController]
[Route("api/v1/me/account-legal-consents")]
[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AccountLegalConsentsController(IAccountLegalConsentService consents, ICurrentContext current,
    WellnessJourneyStore journey, Motor365LegacyPilot? pilot = null) : ControllerBase
{
    private Guid? AccountId => User.HasClaim("aud", "app") ? current.UserId : null;

    private async Task<string?> RequiredLocaleAsync(Guid userId, CancellationToken ct) =>
        await journey.GetLegalLocaleAsync(userId, ct)
            ?? (pilot is null ? null : await pilot.GetLegalLocaleAsync(userId, null, ct));

    [HttpGet]
    public async Task<ActionResult<AccountLegalConsentStatus>> Status(
        [FromQuery] string locale = "es", CancellationToken ct = default)
    {
        if (AccountId is not { } userId) return Forbid();
        var requiredLocale = await RequiredLocaleAsync(userId, ct);
        return Ok(requiredLocale is null
            ? await consents.GetStatusAsync(userId, locale, ct)
            : await consents.GetJourneyStatusAsync(userId, requiredLocale, ct));
    }

    [HttpPost("acceptances")]
    public async Task<ActionResult<LegalConsentReceiptDto>> Accept([FromBody] AcceptAccountLegalDocument request,
        CancellationToken ct)
    {
        if (AccountId is not { } userId) return Forbid();
        var requiredLocale = await RequiredLocaleAsync(userId, ct);
        if (requiredLocale is not null && !string.Equals(requiredLocale, request.Locale, StringComparison.Ordinal))
            return Conflict(new { code = "ACCOUNT_LEGAL_VERSION_CHANGED" });
        var metadata = AccountLegalAcceptanceMetadata.Capture(HttpContext.Connection.RemoteIpAddress?.ToString(),
            Request.Headers.UserAgent.ToString());
        return Ok(requiredLocale is null
            ? await consents.AcceptAsync(userId, request, metadata, ct)
            : await consents.AcceptJourneyAsync(userId, request, metadata, ct));
    }
}
