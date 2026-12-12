using CoppAddresd.Application.DTOs.Ai;
using CoppAddresd.Application.DTOs.LabExam;
using CoppAddresd.Application.Features.Chat;
using CoppAddresd.Application.Features.Threads;
using CoppAddresd.Application.Features.Wellness;

namespace CoppAddresd.Application.Interfaces;

public interface IAiServiceClient
{
    Task<NudgeDraft?> DraftNudgeAsync(NudgeInput input, CancellationToken ct) =>
        Task.FromResult<NudgeDraft?>(null);

    Task<ChatResponse> ChatAsync(ChatRequest request, CancellationToken ct = default);

    IAsyncEnumerable<SseEvent> StreamChatAsync(ChatRequest request, CancellationToken ct = default);

    /// <summary>
    /// Stream crudo (líneas SSE verbatim) del chat. Cuando
    /// <paramref name="onControlSignal"/> no es null, las líneas
    /// <c>event: control_signal</c> + la siguiente <c>data:</c> (señal interna
    /// de la fase 2 de controles) se CONSUMEN en el cliente y se entregan por
    /// el callback — jamás se yield downstream; el resto del stream viaja
    /// byte a byte.
    /// </summary>
    IAsyncEnumerable<StreamChatChunk> StreamRawAsync(
        ChatRequest request,
        Action<string>? onControlSignal = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Solicita la generación de un plan (<c>nutrition</c> | <c>exercise</c>)
    /// condicionado por el contexto clínico consolidado y las restricciones de
    /// seguridad aplicables al paciente.
    /// </summary>
    Task<AiPlanResult> GeneratePlanAsync(
        string type,
        ClinicalContextDto context,
        IReadOnlyList<RestrictionDto> restrictions,
        CancellationToken ct = default
    );

    /// <summary>
    /// Inyecta un mensaje proactivo del bot en el thread estable del usuario
    /// (sin LLM, costo cero). Best-effort: si el AI Service no está disponible
    /// el caller decide si falla la operación global (el push es lo principal).
    /// <paramref name="role"/>: <c>bot</c> (visible en el historial) o
    /// <c>system</c> (solo contexto del LLM, invisible para la app).
    /// </summary>
    Task<ProactiveMessageResult> ProactiveMessageAsync(
        Guid userId,
        string message,
        string agentTypeId = "base",
        string role = "bot",
        CancellationToken ct = default
    );

    /// <summary>
    /// Entrega un mensaje proactivo de Vita desde plantilla cerrada
    /// (<c>POST /internal/agents/proactive/deliver</c>, sin LLM): el ai-service
    /// renderiza, valida con <c>classify_output</c>, inyecta en el hilo
    /// <c>proactive-{userId}</c> y devuelve el texto aprobado para el push.
    /// Idempotente por <c>event_id</c>. Lanza ante error HTTP o de red.
    /// </summary>
    Task<ProactiveDeliveryResult> DeliverProactiveAsync(
        ProactiveDeliveryRequest request,
        CancellationToken ct = default
    );

    /// <summary>
    /// Lee el estado del historial de un thread del AI Service (canal interno
    /// con X-Internal-Key): resumen (messageCount + lastMessage) y —contrato
    /// aditivo— los mensajes visibles en orden (la página solicitada, tope 100
    /// visibles). <paramref name="limit"/> y <paramref name="before"/>
    /// paginan el historial desde el más reciente (<c>before</c> = offset
    /// devuelto como <c>nextCursor</c>); sin valor, el AI Service aplica sus
    /// defaults. Es lo que el paciente debe ver al abrir el chat tras un
    /// re-login o un push proactivo.
    /// </summary>
    Task<ThreadStateResult> GetThreadStateAsync(
        string threadId,
        string userId,
        int? limit = null,
        int? before = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Señal interna de apertura Vita derivada por BACK de aud=app, nunca del cliente.
    /// Registra la retención sin exigir procesamiento de voz; la firma anterior conserva su comportamiento.
    /// </summary>
    Task<ThreadStateResult> GetThreadStateAsync(string threadId, string userId,
        int? limit, int? before, CancellationToken ct, bool supportsVita)
        => GetThreadStateAsync(threadId, userId, limit, before, ct);

    /// <summary>
    /// Vacía el historial del propietario autenticado y devuelve la confirmación persistida por AI.
    /// No exige consentimiento de lectura; nunca degrada fallos a una confirmación local.
    /// </summary>
    Task<ThreadHistoryClearResult> ClearThreadHistoryAsync(
        string threadId, string userId, CancellationToken ct = default);

    /// <summary>Opt-in interno solo tras autorizar paciente/propiedad y consentimiento chat+voz.</summary>
    async Task<ThreadStateResult> GetThreadStateWithVoiceSyncAsync(string threadId, string userId,
        int? limit = null, int? before = null, CancellationToken ct = default)
    {
        var state = await GetThreadStateAsync(threadId, userId, limit, before, ct);
        return state with { VoiceSyncStatus = "unavailable" };
    }

    /// <summary>Sincronización de voz autorizada con señal interna de apertura de la app.</summary>
    Task<ThreadStateResult> GetThreadStateWithVoiceSyncAsync(string threadId, string userId,
        int? limit, int? before, CancellationToken ct, bool supportsVita)
        => GetThreadStateWithVoiceSyncAsync(threadId, userId, limit, before, ct);

    /// <summary>
    /// Registra el feedback del paciente sobre una respuesta del chat
    /// (rating 1-5 + comentario opcional). Canal interno con X-Internal-Key;
    /// alimenta la adaptive memory del AI Service. El <c>userId</c> proviene
    /// del JWT del backend, nunca del cliente.
    /// </summary>
    Task<ChatFeedbackResponseDto> SendFeedbackAsync(
        ChatFeedbackRequestDto request,
        string userId,
        CancellationToken ct = default
    );

    /// <summary>
    /// Envía un archivo de examen de laboratorio al AI Service vía multipart/form-data
    /// y devuelve las métricas extraídas y el resumen textual para el chat.
    /// Canal interno (X-Internal-Key); el frontend jamás llama directo.
    /// </summary>
    Task<LabExamAiResponse> ExtractLabMetricsAsync(
        Guid patientId,
        Guid batchId,
        Stream fileStream,
        string fileName,
        string contentType,
        string? threadId = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Genera la narración empática del examen (segundo request, canal interno
    /// con X-Internal-Key) a partir de la tabla de evolución pre-computada en
    /// .NET. Best-effort por contrato: cualquier fallo (404 de un ai-service
    /// anterior, timeout, red, payload inválido) devuelve cadena vacía y el
    /// caller usa el summary — nunca lanza ni debe romper el upload ni disparar
    /// la compensación S3.
    /// </summary>
    Task<string> NarrateLabExamAsync(
        Guid patientId,
        Guid batchId,
        IReadOnlyList<LabExamAiMetricDto> metrics,
        IReadOnlyDictionary<string, MetricEvolution> previousMeasurements,
        string? language,
        CancellationToken ct = default
    );

    /// <summary>
    /// Emite una sesión temporal de voz (ElevenLabs Agents) para un paciente
    /// autenticado. Canal interno (X-Internal-Key): la API key de ElevenLabs
    /// vive solo en el ai-service y el cliente recibe un signed URL de vida
    /// corta. Los identificadores provienen del JWT del backend, nunca del
    /// cliente.
    /// </summary>
    Task<VoiceSessionResponseDto> CreateVoiceSessionAsync(
        VoiceSessionInternalRequest request,
        CancellationToken ct = default
    );

    /// <summary>Revoca una sesión de voz del mismo usuario, sin depender del consentimiento retirado.</summary>
    Task RevokeVoiceSessionAsync(string sessionId, string userId, CancellationToken ct = default)
        => throw new NotSupportedException("Revocación de voz no implementada.");
}
