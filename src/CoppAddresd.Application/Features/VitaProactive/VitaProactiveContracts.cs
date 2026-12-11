using CoppAddresd.Domain.Entities.VitaProactive;

namespace CoppAddresd.Application.Features.VitaProactive;

/// <summary>
/// Paciente con opt-in proactivo activo: identidad, zona horaria (día local y
/// silencio nocturno), nombre de pila (variable no clínica) e idioma del push.
/// </summary>
public sealed record VitaProactiveCandidate(
    Guid UserId,
    Guid PatientId,
    string Timezone,
    string FirstName,
    string Language);

/// <summary>
/// Señales no clínicas leídas para decidir si un disparador está vivo.
/// <c>Status</c> distinto de <c>ok</c> obliga a callar (<c>missing_data</c>).
/// Solo enteros de racha/días y el código del siguiente paso; nunca valores.
/// </summary>
public sealed record VitaProactiveSignals(
    string Status,
    bool PlanActiveToday,
    int StepsToday,
    bool DayClosed,
    int StreakDays,
    int? DaysSinceLastActivity,
    int? DaysSinceLastWeight,
    string? NextStepKind,
    DateTime AsOf)
{
    public bool IsOk => Status == "ok";

    public static VitaProactiveSignals Unavailable(DateTime asOf) =>
        new("unavailable", false, 0, false, 0, null, null, null, asOf);
}

/// <summary>Lee las señales de un candidato. Las caras (peso, siguiente paso) solo si su disparador está en juego.</summary>
public interface IVitaProactiveSignalReader
{
    Task<VitaProactiveSignals> ReadAsync(
        VitaProactiveCandidate candidate,
        DateOnly localDate,
        IReadOnlySet<string> triggers,
        CancellationToken ct);
}

/// <summary>Persistencia de preferencias y del rastro de eventos proactivos.</summary>
public interface IVitaProactiveRepository
{
    /// <summary>
    /// Pacientes activos con opt-in (preferencia habilitada y consentida),
    /// paginados por keyset sobre <c>user_id</c> (página tras <paramref name="afterUserId"/>).
    /// </summary>
    Task<IReadOnlyList<VitaProactiveCandidate>> ListCandidatesAsync(Guid? afterUserId, int limit, CancellationToken ct);

    /// <summary>Candidato por usuario (para eventos en cola); null si el paciente no está activo.</summary>
    Task<VitaProactiveCandidate?> GetCandidateAsync(Guid userId, CancellationToken ct);

    /// <summary>Eventos en cola (<c>queued</c>) más antiguos primero.</summary>
    Task<IReadOnlyList<VitaProactiveEvent>> ListQueuedAsync(int limit, CancellationToken ct);

    Task<VitaProactivePreference?> GetPreferenceAsync(Guid userId, CancellationToken ct);

    /// <summary>Crea o reemplaza las preferencias del usuario.</summary>
    Task SavePreferenceAsync(VitaProactivePreference preference, CancellationToken ct);

    /// <summary>Eventos enviados del usuario desde <paramref name="sinceUtc"/> (presupuesto y puntuación).</summary>
    Task<IReadOnlyList<VitaProactiveEvent>> ListSentSinceAsync(Guid userId, DateTime sinceUtc, CancellationToken ct);

    /// <summary>
    /// Reclama el envío insertando el evento en <c>evaluating</c>. Devuelve
    /// false si otro evento vivo (queued/evaluating/sent) ya ocupa
    /// (usuario, tema, día local): índice único parcial, seguro entre instancias.
    /// </summary>
    Task<bool> TryClaimNewAsync(VitaProactiveEvent evt, CancellationToken ct);

    /// <summary>Pasa un evento de <c>queued</c> a <c>evaluating</c> de forma atómica.</summary>
    Task<bool> TryClaimQueuedAsync(Guid eventId, CancellationToken ct);

    /// <summary>
    /// Registra una supresión. Acotado a una fila por (usuario, tema, día,
    /// motivo) para que las pasadas cada 15 min no inflen el rastro.
    /// </summary>
    Task RecordSuppressedAsync(VitaProactiveEvent evt, CancellationToken ct);

    /// <summary>Cierra un evento existente con su decisión final.</summary>
    Task CompleteAsync(Guid eventId, VitaProactiveOutcome outcome, CancellationToken ct);

    /// <summary>Evento del usuario (anti-IDOR: null si no existe o es de otro).</summary>
    Task<VitaProactiveEvent?> GetEventAsync(Guid eventId, Guid userId, CancellationToken ct);

    /// <summary>Aplica feedback al evento y, si es <c>mute_topic</c>, silencia el tema en las preferencias.</summary>
    Task ApplyFeedbackAsync(VitaProactiveEvent evt, string kind, DateTime nowUtc, CancellationToken ct);
}

/// <summary>Decisión final de un evento.</summary>
public sealed record VitaProactiveOutcome(
    string Decision,
    string? Reason,
    string? Channel = null,
    string? MessageId = null,
    string? TemplateVersion = null,
    string? DataRefs = null);

/// <summary>
/// Cola de disparadores por evento (<c>checkin_wrap</c>, <c>welcome_back</c>):
/// inserta un evento <c>queued</c> que el hosted service procesa en su
/// siguiente pasada corta. Sin opt-in no encola nada.
/// </summary>
public interface IVitaProactiveEventQueue
{
    Task<bool> EnqueueAsync(Guid patientId, string trigger, CancellationToken ct);
}
