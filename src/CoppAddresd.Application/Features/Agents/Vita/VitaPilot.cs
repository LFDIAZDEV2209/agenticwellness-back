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
public sealed record PilotInput(string SessionId, string Operation, long Revision, string? Screen = null,
    bool SupportsBatch = false);

/// <summary>Estado transitorio compartido. Los recibos clínicos se conservan en su propio dominio.</summary>
public sealed record PilotFrame(long Revision, string Screen, PilotStep[] Steps, int Index = 0,
    string? Ready = null, int PlanVersion = 1, long? PublishedAtMs = null, bool SupportsBatch = false);

/// <summary>Comparación atómica contra la revisión leída.</summary>
public interface IPilotStore
{
    /// <summary>Lee la sesión. Si existe pero no se puede abrir, lanza <c>VITA_PILOT_SESSION_LOST</c>.</summary>
    Task<PilotFrame?> ReadAsync(string key, CancellationToken ct);
    /// <summary>Retira una sesión que ya nadie puede abrir. Nunca borra una legible.</summary>
    Task DiscardUnreadableAsync(string key, CancellationToken ct);
    Task WaitAsync(string key, long revision, CancellationToken ct);
    Task<bool> ReplaceAsync(string key, PilotFrame? previous, PilotFrame next, CancellationToken ct);
}

/// <summary>Catálogo cerrado. Los únicos campos editables proceden de una propuesta protegida.</summary>
public static class PilotRules
{
private static readonly JsonElement Contract = LoadContract();
    private static readonly Dictionary<string, HashSet<string>> Catalog = Contract.GetProperty("items")
        .GetProperty("oneOf").EnumerateArray().Select(v => v.GetProperty("properties"))
        .ToDictionary(p => p.GetProperty("type").GetProperty("const").GetString()!,
            p => p.GetProperty("target").GetProperty("enum").EnumerateArray()
                .Select(t => t.GetString()!).ToHashSet(StringComparer.Ordinal));

    private static JsonElement LoadContract()
    {
        using var stream = typeof(PilotRules).Assembly.GetManifestResourceStream("vita-pilot-v1.schema.json")
            ?? throw new InvalidOperationException("Falta el catálogo del piloto v1");
        return JsonSerializer.Deserialize<JsonElement>(stream);
    }

    public static bool Screen(string? value) => value is not null && Catalog["navigate"].Contains(value);

    public static bool Valid(PilotStep[]? steps, bool batch = false)
    {
        if (steps is null || steps.Length < Contract.GetProperty("minItems").GetInt32() ||
            steps.Length > Contract.GetProperty("maxItems").GetInt32()) return false;
        var captures = 0;
        foreach (var step in steps)
        {
            if (step is { Type: "navigate" } && Screen(step.Destination) &&
                step == new PilotStep("navigate", step.Destination)) continue;
            if (step is { Target: not null, Type: not null and not ("navigate" or "capture") } &&
                step == new PilotStep(step.Type, Target: step.Target) &&
                Catalog.TryGetValue(step.Type, out var targets) && targets.Contains(step.Target)) continue;
            if (++captures > (batch ? Contract.GetProperty("maxItems").GetInt32() : Contract.GetProperty("maxContains").GetInt32()) ||
                step is not { Type: "capture_proposal", Target: null, Kind: not null,
                    Destination: null, ProposalId.Length: > 0 and <= VitaCaptureRules.MaxTokenLength,
                    Resumen.Length: > 0 and <= 256, ExpiresAt: not null, RequiresAdditionalConfirmation: not null,
                    Campos: { ValueKind: JsonValueKind.Object } } || !Catalog["capture"].Contains(step.Kind))
                return false;
        }
        if (captures <= 1) return true;
        // Solo un prefijo de propuestas distintas, sin operaciones intercaladas ni decisiones inusuales.
        var group = steps.Take(captures).ToArray();
        return group.All(s => s.ProposalId is not null && s.RequiresAdditionalConfirmation == false)
            && group.Select(s => s.ProposalId).Distinct(StringComparer.Ordinal).Count() == captures
            && group.Select(s => s.Kind).Distinct(StringComparer.Ordinal).Count() == captures;
    }

    public static string Digest(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

/// <summary>Orquesta una revisión por transición y revalida permisos en todas las lecturas.</summary>
public sealed class VitaPilot(VitaPatientAccess access, IVitaCaptureProposalTokens tokens, ISender sender,
    IPilotStore store, TimeProvider clock, ILogger<VitaPilot> log, IVitaVoiceEvents? events = null)
{
    private const string Stale = "VITA_PILOT_STALE";

    /// <summary>La app responde a este código abriendo otra sesión del piloto en la misma llamada.</summary>
    public const string SessionLost = "VITA_PILOT_SESSION_LOST";

    public async Task<PilotFrame?> ExchangeAsync(Guid owner, PilotInput input, CancellationToken ct,
        PilotStep[]? publication = null)
    {
        try { return await ExchangeCoreAsync(owner, input, ct, publication); }
        catch (BusinessRuleViolationException ex) when (ex.Message == Stale)
        {
            if (input.Operation is "publish" or "ready" or "mounted" or "cancel")
                Record(owner, input.SessionId, VitaVoiceEvent.New(input.Operation, "stale"));
            throw;
        }
    }

    /// <summary>
    /// Sin el almacén Vita contesta hablando y el turno acaba como completado: el fallo se registra
    /// aparte. Se registra aunque la app se recupere abriendo otra sesión.
    /// </summary>
    private async Task<T> StoreAsync<T>(Guid owner, string sessionId, Func<Task<T>> call)
    {
        try { return await call(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Record(owner, sessionId, VitaVoiceEvent.New("pilot_context", "unavailable",
                reason: ex is BusinessRuleViolationException { Message: SessionLost } ? "decrypt" : "store"));
            throw;
        }
    }

    private void Record(Guid owner, string sessionId, VitaVoiceEvent item) =>
        events?.Emit(new("api", [item], SessionId: sessionId, UserId: owner));

    private async Task<PilotFrame?> ExchangeCoreAsync(Guid owner, PilotInput input, CancellationToken ct,
        PilotStep[]? publication)
    {
        if (input.SessionId is not { Length: >= 1 and <= 200 } ||
            input.SessionId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw VitaCaptureRules.Invalid("sessionId", "VITA_PILOT_INVALID");
        var patient = await access.RequireChatAndVoiceAsync(owner, ct);
        var key = PilotRules.Digest($"{owner:N}:{input.SessionId}");
        if (input.Operation == "events")
        {
            await StoreAsync(owner, input.SessionId, async () =>
            {
                await store.WaitAsync(key, input.Revision, ct);
                return true;
            });
            await access.RequireChatAndVoiceAsync(owner, ct);
        }
        PilotFrame? frame;
        try { frame = await StoreAsync(owner, input.SessionId, () => store.ReadAsync(key, ct)); }
        catch (BusinessRuleViolationException ex) when (ex.Message == SessionLost &&
            input is { Operation: "start", Revision: 0 })
        {
            await store.DiscardUnreadableAsync(key, ct);
            frame = null;
        }
        if (input.Operation == "context") return frame;
        if (frame is null && input.Revision > 0) throw new BusinessRuleViolationException(SessionLost);
        if (input.Operation is "read" or "events") return frame?.Revision > input.Revision ? frame : null;
        if (input.Revision != (frame?.Revision ?? 0)) throw Conflict();
        var revision = (frame?.Revision ?? clock.GetUtcNow().ToUnixTimeMilliseconds()) + 1;
        PilotFrame next;
        if (frame is null)
        {
            if (input.Operation != "start" || !PilotRules.Screen(input.Screen)) throw Conflict();
            next = new(revision, input.Screen!, [], SupportsBatch: input.SupportsBatch);
        }
        else if (input.Operation == "publish" && publication is not null && frame.Steps.Length == 0)
        {
            if (!PilotRules.Valid(publication, frame.SupportsBatch))
                throw VitaCaptureRules.Invalid("steps", "VITA_PILOT_INVALID");
            for (var pos = 0; pos < publication.Length; pos++)
            {
                if (publication[pos].ProposalId is not { } token) continue;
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
            next = new(revision, frame.Screen, publication, PublishedAtMs: clock.GetUtcNow().ToUnixTimeMilliseconds(),
                SupportsBatch: frame.SupportsBatch);
        }
        else if (input.Operation is "cancel" or "screen" && PilotRules.Screen(input.Screen) &&
            (input.Operation == "cancel" || frame.Steps.Length == 0))
            next = new(revision, input.Screen!, [], SupportsBatch: frame.SupportsBatch);
        else if (input.Operation == "ready" && PilotRules.Screen(input.Screen) &&
            frame.Steps.ElementAtOrDefault(frame.Index)?.ProposalId is { } pending && frame.Ready is null &&
            frame.Steps[frame.Index].ExpiresAt > clock.GetUtcNow())
        {
            var proposals = frame.Steps.Where(s => s.ProposalId is not null).ToArray();
            if (proposals.Any(s => s.ExpiresAt <= clock.GetUtcNow())) throw Conflict();
            var summary = proposals.Length == 1 ? pending : string.Join("\n", proposals.Select(s => s.ProposalId));
            next = frame with { Revision = revision, Screen = input.Screen!, Ready = PilotRules.Digest(summary) };
        }
        else if (input.Operation == "mounted" && frame.Steps.ElementAtOrDefault(frame.Index) is { } step &&
            PilotRules.Screen(input.Screen) && (step.Destination == input.Screen ||
                (step.Target is not null && input.Screen == frame.Screen) ||
                (step.ProposalId is not null && frame.Ready is not null && input.Screen == frame.Screen)))
        {
            if (step.ProposalId is { } proposalId &&
                await sender.Send(new FindVitaReceipt(owner, proposalId), ct) is null) throw Conflict();
            next = frame.Index + 1 == frame.Steps.Length
                ? new(revision, input.Screen!, [], SupportsBatch: frame.SupportsBatch)
                : frame with { Revision = revision, Index = frame.Index + 1, Screen = input.Screen!,
                    Ready = frame.Steps[frame.Index + 1].ProposalId is not null ? frame.Ready : null };
        }
        else throw Conflict();
        if (!await StoreAsync(owner, input.SessionId, () => store.ReplaceAsync(key, frame, next, ct))) throw Conflict();
        if (input.Operation is "mounted" or "ready" && frame?.PublishedAtMs is { } started)
            log.LogInformation("Vita piloto publicación a montaje {ElapsedMs} ms paso {Index}",
                clock.GetUtcNow().ToUnixTimeMilliseconds() - started, frame.Index);
        log.LogInformation("Vita piloto {Operation} revisión {Revision} paso {Index}",
            input.Operation, revision, next.Index);
        var code = input.Operation switch
        {
            "publish" => "published", "ready" => "ready", "mounted" => "mounted", "cancel" => "cancelled", _ => null
        };
        if (code is not null)
        {
            // Montar y preparar se miden desde la publicación y se numeran por paso.
            var stepped = input.Operation is "mounted" or "ready";
            Record(owner, input.SessionId, VitaVoiceEvent.New(input.Operation, code,
                seq: stepped ? frame!.Index : 0,
                elapsedMs: stepped && frame!.PublishedAtMs is { } published
                    ? clock.GetUtcNow().ToUnixTimeMilliseconds() - published : null,
                screen: next.Screen, tool: stepped ? frame!.Steps[frame.Index].Kind : null));
        }
        return next;
    }

    private static BusinessRuleViolationException Conflict() => new(Stale);
}
