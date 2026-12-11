using CoppAddresd.Application.Features.VitaProactive;
using Microsoft.Extensions.Options;

namespace CoppAddresd.Api.BackgroundJobs;

/// <summary>
/// Pasadas periódicas de Vita proactiva: evaluación completa de candidatos
/// cada <c>VitaProactive:TickMinutes</c> (15) y, entre medias, la cola de
/// eventos (check-in cerrado, regreso tras pausa) cada
/// <c>VitaProactive:QueuePollSeconds</c> (60). El kill switch
/// <c>VitaProactive:Enabled</c> se relee en cada pasada (IOptionsMonitor):
/// apagarlo detiene los envíos sin redesplegar. Sin estado entre instancias:
/// la reclamación por índice único evita envíos duplicados.
/// </summary>
public sealed class VitaProactiveHostedService(
    IServiceScopeFactory scopeFactory,
    IOptionsMonitor<VitaProactiveSettings> options,
    TimeProvider clock,
    ILogger<VitaProactiveHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextFull = clock.GetUtcNow();
        while (!stoppingToken.IsCancellationRequested)
        {
            var settings = options.CurrentValue;
            var poll = TimeSpan.FromSeconds(Math.Clamp(settings.QueuePollSeconds, 15, 3600));
            if (settings.Enabled)
            {
                var full = clock.GetUtcNow() >= nextFull;
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var job = scope.ServiceProvider.GetRequiredService<VitaProactiveJob>();
                    var result = full ? await job.RunAsync(stoppingToken) : await job.RunQueueAsync(stoppingToken);
                    if (full || result.Sent + result.Suppressed + result.Blocked + result.Failed > 0)
                        logger.LogInformation(
                            "Vita proactiva ({Mode}): evaluados={Evaluated} enviados={Sent} suprimidos={Suppressed} bloqueados={Blocked} fallidos={Failed}",
                            full ? "completa" : "cola", result.Evaluated, result.Sent, result.Suppressed,
                            result.Blocked, result.Failed);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // El job nunca tira abajo el host: la próxima pasada reintenta.
                    logger.LogError(ex, "Falló la pasada de Vita proactiva.");
                }
                if (full)
                    nextFull = clock.GetUtcNow() + TimeSpan.FromMinutes(Math.Clamp(settings.TickMinutes, 1, 1440));
            }

            try
            {
                await Task.Delay(poll, clock, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
