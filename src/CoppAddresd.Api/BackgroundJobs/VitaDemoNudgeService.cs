using CoppAddresd.Application.Features.VitaProactive;
using CoppAddresd.Domain.Entities.VitaProactive;
using CoppAddresd.Infrastructure.Persistence;
using CoppAddresd.Infrastructure.Services;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CoppAddresd.Api.BackgroundJobs;

/// <summary>In demo mode the general candidate scan is replaced by the explicit MED-1 list.</summary>
public sealed class VitaDemoNudgeService(IServiceScopeFactory scopes, IConfiguration config,
    IOptionsMonitor<VitaProactiveSettings> options, TimeProvider clock, ILogger<VitaDemoNudgeService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var settings = options.CurrentValue;
            if (MedicationReminderTestScope.IsDemoOnly(config))
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var now = clock.GetUtcNow().UtcDateTime;
                    await db.Set<VitaActivity>().Where(x => x.ExpiresAt <= now).ExecuteDeleteAsync(ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Vita activity expiry failed ({Error})", ex.GetType().Name);
                }
                if (settings.Enabled && config.GetValue<bool>("Fcm:Enabled"))
                    foreach (var user in MedicationReminderTestScope.DemoUserIds(config))
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            await using var scope = scopes.CreateAsyncScope();
                            var provider = scope.ServiceProvider;
                            await provider.GetRequiredService<VitaNudges>()
                                .PushAsync(user, config, provider.GetRequiredService<ISender>(), ct);
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        {
                            logger.LogWarning("Vita demo push failed ({Error})", ex.GetType().Name);
                        }
                    }
            }
            await Task.Delay(TimeSpan.FromMinutes(Math.Clamp(settings.TickMinutes, 1, 1440)), clock, ct);
        }
    }
}
