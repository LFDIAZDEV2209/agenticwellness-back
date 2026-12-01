using System.Globalization;
using CoppAddresd.Auth.Authorization;
using CoppAddresd.Auth.Constants;
using CoppAddresd.Auth.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CoppAddresd.Auth.Controllers;

[ApiController]
[Route("api/auth/erp/subscriptions")]
[Authorize]
[RequireErpAudience]
[RequirePermission(PermissionCodes.SystemAdminSettings)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PaidSubscriptionTraceController(PaidSubscriptionTraceService subscriptions) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<PaidSubscriptionTracePage>> List(
        CancellationToken ct, [FromQuery] string? q, [FromQuery] string? status,
        [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 25)
    {
        q = q?.Trim();
        if (page < 1 || pageSize is < 1 or > 100 || ((long)page - 1) * pageSize > int.MaxValue
            || q?.Length > 254
            || status is not (null or "trial" or "active" or "expired" or "canceled")
            || !TryDate(from, out var start) || !TryDate(to, out var end) || start > end)
            return BadRequest(new { code = "invalid_subscription_filters" });

        var fromUtc = start?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var beforeUtc = end is { } lastDay && lastDay < DateOnly.MaxValue
            ? lastDay.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)
            : (DateTime?)null;

        return await subscriptions.ListAsync(q, status, fromUtc, beforeUtc, page, pageSize, ct);
    }

    [HttpGet("{paymentId:guid}")]
    public async Task<ActionResult<PaidSubscriptionTraceDetail>> Detail(Guid paymentId, CancellationToken ct)
    {
        var result = await subscriptions.DetailAsync(paymentId, ct);
        if (result is null)
            return NotFound();
        return result;
    }

    private static bool TryDate(string? input, out DateOnly? result)
    {
        result = null;
        if (input is null)
            return true;
        if (!DateOnly.TryParseExact(input, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return false;
        result = date;
        return true;
    }
}
