using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CoppAddresd.Domain.Exceptions;
using Microsoft.Extensions.Logging;
using MediatR;

namespace CoppAddresd.Application.Features.Agents.Vita;

/// <summary>El índice del paso determina su dependencia. Nunca se aceptan comandos de DOM.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PilotStep(string Type, string? Destination = null, string? ProposalId = null,
    string? Kind = null, string? Resumen = null, JsonElement? Campos = null,
    DateTimeOffset? ExpiresAt = null, bool? RequiresAdditionalConfirmation = null, string? Target = null);

/// <summary>Mensajes del dispositivo. Ningún comando del piloto confirma una escritura.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PilotInput(string SessionId, string Operation, long Revision, string? Screen = null);

/// <summary>Estado transitorio compartido. Los recibos clínicos se conservan en su propio dominio.</summary>
public sealed record PilotFrame(long Revision, string Screen, PilotStep[] Steps, int Index = 0,
    string? Ready = null, int PlanVersion = 1);

/// <summary>Comparación atómica contra la revisión leída.</summary>
public interface IPilotStore
{
    Task<PilotFrame?> ReadAsync(string key, CancellationToken ct);
    Task<bool> ReplaceAsync(string key, PilotFrame? previous, PilotFrame next, CancellationToken ct);
}

/// <summary>Catálogo cerrado. Los únicos campos editables proceden de una propuesta protegida.</summary>
public static class PilotRules
{
    public static bool Screen(string? value) => value is "home" or "wellness-plan" or "protocol"
        or "wellness-diet" or "wellness-vitals" or "wellness-checkin" or "wellness-notifications"
        or "wellness-goal" or "wellness-exercise" or "wellness-privacy" or "wellness-year"
        or "prof" or "com" or "medications" or "wellness-supplements" or "wellness-supplements-new"
        or "wellness-symptoms" or "wellness-emergency" or "wellness-weight";

    public static bool Valid(PilotStep[]? steps)
    {
        if (steps is not { Length: >= 1 and <= 5 }) return false;
        var captures = 0;
        for (var i = 0; i < steps.Length; i++)
        {
            var step = steps[i];
            if (step is { Type: "navigate" } && Screen(step.Destination)
                && step == new PilotStep("navigate", step.Destination)) continue;
            if (step is { Target: not null } && step == new PilotStep(step.Type, Target: step.Target)
                && (step.Type, step.Target) is
                    ("scroll_to" or "highlight", "screen.heading" or "nutrition.summary")
                    or ("tap" or "open", "nutrition.entry")
                    or ("select_tab", "nutrition.today" or "nutrition.plan" or "nutrition.history")
                    or ("select_day", "nutrition.today")) continue;
            if (++captures > 1 || step is not { Type: "capture_proposal", Target: null,
                Kind: "record_meal" or "record_checkin" or "record_measurement" or "record_water"
                    or "record_symptom" or "record_medication_dose" or "record_prn_dose" or "snooze_dose"
                    or "close_day" or "complete_protocol_step" or "complete_exercise",
                Destination: null, ProposalId.Length: > 0 and <= VitaCaptureRules.MaxTokenLength,
                Resumen.Length: > 0 and <= 256, ExpiresAt: not null, RequiresAdditionalConfirmation: not null,
                Campos: { ValueKind: JsonValueKind.Object } }) return false;
        }
        return true;
    }

    public static string Digest(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

/// <summary>Orquesta una revisión por transición y revalida permisos en todas las lecturas.</summary>
public sealed class VitaPilot(VitaPatientAccess access, IVitaCaptureProposalTokens tokens, ISender sender,
    IPilotStore store, TimeProvider clock, ILogger<VitaPilot> log)
{
    public async Task<PilotFrame?> ExchangeAsync(Guid owner, PilotInput input, CancellationToken ct,
        PilotStep[]? publication = null)
    {
        if (input.SessionId is not { Length: >= 1 and <= 200 } ||
            input.SessionId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw VitaCaptureRules.Invalid("sessionId", "VITA_PILOT_INVALID");
        var patient = await access.RequireChatAndVoiceAsync(owner, ct);
        var key = PilotRules.Digest($"{owner:N}:{input.SessionId}");
        var frame = await store.ReadAsync(key, ct);
        if (input.Operation == "context") return frame;
        if (input.Operation == "read") return frame?.Revision > input.Revision ? frame : null;
        if (input.Revision != (frame?.Revision ?? 0)) throw Conflict();
        var revision = (frame?.Revision ?? clock.GetUtcNow().ToUnixTimeMilliseconds()) + 1;
        PilotFrame next;
        if (frame is null)
        {
            if (input.Operation != "start" || !PilotRules.Screen(input.Screen)) throw Conflict();
            next = new(revision, input.Screen!, []);
        }
        else if (input.Operation == "publish" && publication is not null && frame.Steps.Length == 0)
        {
            if (!PilotRules.Valid(publication)) throw VitaCaptureRules.Invalid("steps", "VITA_PILOT_INVALID");
            var pos = Array.FindIndex(publication, s => s.ProposalId is not null);
            if (pos >= 0 && publication[pos].ProposalId is { } token)
            {
                var original = tokens.Unprotect(token);
                if (original.UserId != owner || original.PatientId != patient.Id ||
                    original.Channel != "vita_voice" || original.Data.Tool != publication[pos].Kind ||
                    original.ExpiresAt <= clock.GetUtcNow() || original.ExpiresAt != publication[pos].ExpiresAt ||
                    VitaCaptureRules.RequiresAdditionalConfirmation(original.Data) != publication[pos].RequiresAdditionalConfirmation)
                    throw new ForbiddenException("VITA_PILOT_PROPOSAL");
                if (original.Data.Estimated) await access.RequireAsync(owner, "food", ct);
                // Solo la carga protegida determina los campos que el paciente verá al decidir.
                var data = original.Data;
                var meal = data.Program?.Meal;
                publication[pos] = publication[pos] with
                {
                    Campos = JsonSerializer.SerializeToElement(new
                    {
                        MealCode = meal?.MealCode, Calories = meal?.Calories, ProteinG = meal?.ProteinG,
                        CarbsG = meal?.CarbsG, FatG = meal?.FatG, FiberG = meal?.FiberG, Items = meal?.Items,
                        AmountMl = meal?.AmountMl, MoodScore = data.Program?.MoodScore,
                        data.ObservedAt, data.MetricCode, data.Value, data.UnitCode, data.ScheduledAt,
                        data.Status, data.PrnName, data.Symptom, data.Severity, data.SnoozeMinutes,
                        LocalDate = data.Protocol?.LocalDate ?? data.Program?.LocalDate,
                        Step = data.Protocol?.Step, Minutes = data.Protocol?.Minutes, Day = data.Protocol?.Day,
                        data.Closure
                    }, JsonSerializerOptions.Web)
                };
            }
            next = new(revision, frame.Screen, publication);
        }
        else if (input.Operation is "cancel" or "screen" && PilotRules.Screen(input.Screen) &&
            (input.Operation == "cancel" || frame.Steps.Length == 0))
            next = new(revision, input.Screen!, []);
        else if (input.Operation == "ready" && PilotRules.Screen(input.Screen) &&
            frame.Steps.ElementAtOrDefault(frame.Index)?.ProposalId is { } pending && frame.Ready is null &&
            frame.Steps[frame.Index].ExpiresAt > clock.GetUtcNow())
            next = frame with { Revision = revision, Screen = input.Screen!, Ready = PilotRules.Digest(pending) };
        else if (input.Operation == "mounted" && frame.Steps.ElementAtOrDefault(frame.Index) is { } step &&
            PilotRules.Screen(input.Screen) && (step.Destination == input.Screen ||
                (step.Target is not null && input.Screen == frame.Screen) ||
                (step.ProposalId is not null && frame.Ready is not null && input.Screen == frame.Screen)))
        {
            if (step.ProposalId is { } proposalId &&
                await sender.Send(new FindVitaReceipt(owner, proposalId), ct) is null) throw Conflict();
            next = frame.Index + 1 == frame.Steps.Length ? new(revision, input.Screen!, [])
                : frame with { Revision = revision, Index = frame.Index + 1, Screen = input.Screen!, Ready = null };
        }
        else throw Conflict();
        if (!await store.ReplaceAsync(key, frame, next, ct)) throw Conflict();
        log.LogInformation("Vita piloto {Operation} revisión {Revision} paso {Index}",
            input.Operation, revision, next.Index);
        return next;
    }

    private static BusinessRuleViolationException Conflict() => new("VITA_PILOT_STALE");
}
