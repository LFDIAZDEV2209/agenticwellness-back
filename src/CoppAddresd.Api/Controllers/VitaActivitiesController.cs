using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities.VitaProactive;
using CoppAddresd.Infrastructure.Persistence;
using CoppAddresd.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Api.Controllers;

[ApiController, Authorize(Policy = Motor365PlanController.PatientWritePolicy)]
[Route("api/v1/people/me/vita-proactive/activities")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class VitaActivitiesController(IPatientScopeActor actor, VitaPatientAccess access, AppDbContext db,
    IDataProtectionProvider protection, IConfiguration config, TimeProvider clock) : ControllerBase
{
    public sealed class Registration
    {
        public string? Token { get; init; }
    }

    [NonAction]
    public static bool Valid(string id, string? token) =>
        id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
        && token is { Length: >= 64 and <= 1024 } && token.Length % 2 == 0 && token.All(char.IsAsciiHexDigit);

    [HttpPut("{id}"), RequestSizeLimit(2048)]
    public async Task<IActionResult> Put(string id, Registration input, CancellationToken ct)
    {
        if (actor.UserId is not { } user || !MedicationReminderTestScope.IsDemoOnly(config)
            || !MedicationReminderTestScope.DemoUserIds(config).Contains(user)) return Forbid();
        if (!Valid(id, input.Token)) return BadRequest();
        var patient = await access.RequireActiveAsync(user, ct);
        if (!MedicationReminderTestScope.AppEnabledForUser(config, user, patient.Id)) return Forbid();
        var encrypted = protection.CreateProtector("VitaActivity.v1", user.ToString("N"), id).Protect(input.Token!);
        var expires = clock.GetUtcNow().UtcDateTime.AddHours(8);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO app.vita_activities (user_id, activity_id, protected_token, expires_at)
            VALUES ({user}, {id}, {encrypted}, {expires})
            ON CONFLICT (user_id, activity_id) DO UPDATE
            SET protected_token = EXCLUDED.protected_token, expires_at = EXCLUDED.expires_at
            """, ct);
        return NoContent();
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id, CancellationToken ct)
    {
        if (actor.UserId is not { } user) return Forbid();
        await db.Set<VitaActivity>().Where(x => x.UserId == user && x.ActivityId == id).ExecuteDeleteAsync(ct);
        return NoContent();
    }
}
