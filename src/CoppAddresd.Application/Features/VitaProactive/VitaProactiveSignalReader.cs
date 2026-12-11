using System.Data.Common;
using System.Text.Json;
using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.Wellness365;
using CoppAddresd.Domain.Exceptions;
using MediatR;
using Microsoft.Extensions.Logging;
using C = CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog;

namespace CoppAddresd.Application.Features.VitaProactive;

/// <summary>
/// Señales del corte 1 compuestas desde fuentes existentes, sin mutaciones:
/// pasos y racha del protocolo (<see cref="IProtocolRewards"/>), plan vigente
/// (<see cref="IWellnessPlanGate"/>), fecha del último peso
/// (<see cref="IVitaClinicalReader"/>, solo la fecha) y siguiente paso
/// autorizado (AWA-222). Lo caro solo se lee si su disparador está en juego.
/// </summary>
public sealed class VitaProactiveSignalReader(
    IProtocolRewards rewards,
    IWellnessPlanGate gate,
    IVitaClinicalReader clinical,
    ISender sender,
    TimeProvider clock,
    ILogger<VitaProactiveSignalReader> logger) : IVitaProactiveSignalReader
{
    public async Task<VitaProactiveSignals> ReadAsync(
        VitaProactiveCandidate candidate, DateOnly localDate, IReadOnlySet<string> triggers, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        try
        {
            // Sin plan vigente no hay nada proactivo que decir: estado vacío, no fallo.
            if (await gate.CheckAsync(candidate.PatientId, ct) is not null)
                return new("empty", false, 0, false, 0, null, null, null, now);

            var snapshot = await rewards.ReadAsync(candidate.PatientId, ct);
            if (snapshot.Today.LocalDate != localDate)
                return VitaProactiveSignals.Unavailable(now) with { Status = "stale" };

            var steps = snapshot.Today.Steps.Count(step => step.Key != "chest");
            var previousActive = snapshot.History
                .Where(day => day.LocalDate < localDate && day.Steps.Count > 0)
                .Select(day => (DateOnly?)day.LocalDate)
                .FirstOrDefault();
            int? daysSinceActivity = previousActive is { } prev ? localDate.DayNumber - prev.DayNumber : null;

            int? daysSinceWeight = null;
            if (triggers.Contains(C.MeasureDue))
            {
                var profile = await clinical.GetProfileAsync(candidate.PatientId, localDate, now, ct);
                // Solo la fecha de observación: el valor del peso nunca sale de aquí.
                if (profile.Anthropometry.Weight?.ObservedAt is { } observed)
                    daysSinceWeight = Math.Max(0, localDate.DayNumber - DateOnly.FromDateTime(observed).DayNumber);
            }

            string? nextStep = null;
            if (triggers.Contains(C.CheckinWrap))
                nextStep = await NextStepAsync(candidate.UserId, ct);

            return new("ok", true, steps, snapshot.Today.Closed, snapshot.Streak, daysSinceActivity,
                daysSinceWeight, nextStep, now);
        }
        catch (Exception ex) when (ex is DbException or TimeoutException or TimeZoneNotFoundException
            or InvalidTimeZoneException or NotFoundException or ForbiddenException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Vita proactiva: señales no disponibles ({ErrorType})", ex.GetType().Name);
            return VitaProactiveSignals.Unavailable(now);
        }
    }

    /// <summary>Código del siguiente paso autorizado si la fuente responde <c>ok</c>; null en otro caso.</summary>
    private async Task<string?> NextStepAsync(Guid userId, CancellationToken ct)
    {
        var result = await sender.Send(new GetVitaNextStepQuery(userId), ct);
        if (result.Status != "ok" || result.Data is not { } data) return null;
        try
        {
            using var doc = JsonDocument.Parse(data.GetRawText());
            return doc.RootElement.TryGetProperty("nextStep", out var step)
                && step.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String
                ? kind.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
