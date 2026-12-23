using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CoppAddresd.Application.Common;
using CoppAddresd.Application.DTOs.Ai;
using CoppAddresd.Application.DTOs.LabExam;
using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.Chat;
using CoppAddresd.Application.Features.Threads;
using CoppAddresd.Application.Features.Wellness;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Infrastructure.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly.CircuitBreaker;

namespace CoppAddresd.Infrastructure.Services;

public class AiServiceClient : IAiServiceClient
{
    private readonly HttpClient _httpClient;
    private readonly AiServiceSettings _settings;
    private readonly ILogger<AiServiceClient> _logger;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        // Campos opcionales sin valor no se envían: evita que el ai-service
        // reciba `agent: null` (rechazado con 422 por pydantic) y deja que use
        // sus defaults (ej: agent -> "base").
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public AiServiceClient(
        HttpClient httpClient,
        IOptions<AiServiceSettings> settings,
        ILogger<AiServiceClient> logger
    )
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
        _httpClient.BaseAddress = new Uri(_settings.BaseUrl);
        _httpClient.Timeout = TimeSpan.FromSeconds(_settings.TimeoutSeconds);
    }

    private static object BuildChatPayload(ChatRequest request) =>
        new
        {
            message = AiPromptPrivacy.Redact(
                request.Message, request.UserId, request.PatientId,
                request.ThreadId, request.ChannelMessageId),
            // `agent` no admite null (schema del AI Service, default "base").
            agent = string.IsNullOrWhiteSpace(request.Agent) ? "base" : request.Agent,
            thread_id = request.ThreadId,
            agent_type_id = request.AgentTypeId,
            user_id = request.UserId,
            patient_id = request.PatientId,
            // Contexto de control abierto (fase 2): JsonOpts omite el campo cuando
            // es null (contrato = hoy); un ai-service anterior ignora el campo.
            control_context = request.ControlContext,
            // Idioma de la app del paciente ('es' | 'en'): JsonOpts omite el campo
            // cuando es null (comportamiento byte-idéntico para clientes viejos).
            language = request.Language,
            supports_vita = request.SupportsVita,
            channel = request.Channel,
            channel_message_id = request.ChannelMessageId,
            attachment_ids = request.AttachmentIds is { Count: > 0 } ? request.AttachmentIds : null,
        };

    /// <summary>
    /// Payload de generación de plan: type + contexto clínico consolidado +
    /// restricciones de seguridad. Se serializa con JsonOpts (snake_case), por
    /// lo que los DTOs de contexto se envían acorde al contrato del AI Service.
    /// </summary>
    private static object BuildGeneratePlanPayload(
        string type,
        ClinicalContextDto context,
        IReadOnlyList<RestrictionDto> restrictions
    ) =>
        new
        {
            type,
            clinical_context = context,
            restrictions,
        };

    /// <summary>
    /// Header de autenticación del canal interno backend → AI Service. El
    /// frontend jamás lo conoce; la clave vive solo en configuración
    /// (appsettings/variables de entorno, gitignoreado).
    /// </summary>
    private void AddInternalKeyHeader(HttpRequestMessage request)
    {
        if (string.IsNullOrWhiteSpace(_settings.InternalApiKey))
        {
            _logger.LogWarning(
                "AiService:InternalApiKey no configurada — el AI Service rechazará la llamada (401/503)."
            );
            return;
        }
        request.Headers.TryAddWithoutValidation("X-Internal-Key", _settings.InternalApiKey);
    }

    public async Task<ChatResponse> ChatAsync(ChatRequest request, CancellationToken ct = default)
    {
        _logger.LogDebug("Calling AI service chat endpoint");
        var payload = BuildChatPayload(request);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, _settings.ChatEndpoint)
        {
            Content = JsonContent.Create(payload, options: JsonOpts),
        };
        httpRequest.Options.Set(AiConsentSubject.Key, new("chat",
            PatientId: Guid.TryParse(request.PatientId, out var consentPatientId) ? consentPatientId : null,
            UserId: Guid.TryParse(request.UserId, out var consentUserId) ? consentUserId : null));
        var withAttachments = request.AttachmentIds is { Count: > 0 };
        if (request.ChannelMessageId is not null || withAttachments)
            httpRequest.Options.Set(HttpClientResilienceExtensions.SingleAttempt, true);
        AddInternalKeyHeader(httpRequest);

        // JsonOpts (snake_case + case-insensitive + WhenWritingNull): el
        // payload se serializa acorde al contrato del ai-service y la
        // respuesta (`answer`/`thread_id`/`execution_id`/`agent`/
        // `suggestions`) se deserializa correctamente. Los errores se
        // propagan como AiServiceException para habilitar el re-sync del agente.
        try
        {
            using var response = await _httpClient.SendAsync(httpRequest, ct);
            if (!response.IsSuccessStatusCode)
            {
                if (withAttachments)
                    throw await VitaAttachmentHttpErrors.ReadAsync(response, ct, forChat: true)
                        ?? (Exception)new AiServiceException((int)response.StatusCode, "Error en el chat Vita.");
                ThrowForResponse(response);
            }

            var result = await response.Content.ReadFromJsonAsync<ChatResponseJson>(JsonOpts, ct);
            if (withAttachments && result is null) throw VitaAttachmentException.InvalidResponse();
            return new ChatResponse(result!.Reply, result.ThreadId, result.ExecutionId, result.Agent,
                result.Suggestions, result.ControlSignal, result.Actions, result.Sources ?? result.DataSources,
                result.VersionId, withAttachments ? result.Attachments : null);
        }
        catch (OperationCanceledException) when (withAttachments && !ct.IsCancellationRequested)
        { throw VitaAttachmentException.Unavailable(); }
        catch (Exception ex) when (withAttachments && ex is HttpRequestException or BrokenCircuitException or IOException)
        { throw VitaAttachmentException.Unavailable(); }
        catch (JsonException) when (withAttachments)
        { throw VitaAttachmentException.InvalidResponse(); }
    }

    public async Task<AiPlanResult> GeneratePlanAsync(
        string type,
        ClinicalContextDto context,
        IReadOnlyList<RestrictionDto> restrictions,
        CancellationToken ct = default
    )
    {
        _logger.LogInformation("Generating {Type} plan via AI service", type);
        var payload = BuildGeneratePlanPayload(type, context, restrictions);

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            _settings.PlanGenerateEndpoint
        )
        {
            Content = JsonContent.Create(payload, options: JsonOpts),
        };
        httpRequest.Options.Set(AiConsentSubject.Key, new("patient-ai", PatientId: context.SubjectPatientId));
        AddInternalKeyHeader(httpRequest);

        using var response = await _httpClient.SendAsync(httpRequest, ct);
        if (!response.IsSuccessStatusCode)
            ThrowForResponse(response);

        var result = await response.Content.ReadFromJsonAsync<GeneratePlanResponseJson>(
            JsonOpts,
            ct
        );
        if (
            result is null
            || result.Plan.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
        )
        {
            throw new AiServiceException(
                (int)response.StatusCode,
                "El AI Service no devolvió un plan en la respuesta."
            );
        }

        _logger.LogInformation("AI service returned {Type} plan", result.Type);
        return new AiPlanResult(result.Type, result.Plan);
    }

    public async IAsyncEnumerable<SseEvent> StreamChatAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken ct = default
    )
    {
        await foreach (var chunk in StreamRawInternalAsync(request, null, ct))
        {
            var evt = ParseSseEvent(chunk);
            if (evt is not null)
                yield return evt;
        }
    }

    public async IAsyncEnumerable<StreamChatChunk> StreamRawAsync(
        ChatRequest request,
        Action<string>? onControlSignal = null,
        [EnumeratorCancellation] CancellationToken ct = default
    )
    {
        await foreach (var chunk in StreamRawInternalAsync(request, onControlSignal, ct))
        {
            yield return chunk;
        }
    }

    private async IAsyncEnumerable<StreamChatChunk> StreamRawInternalAsync(
        ChatRequest request,
        Action<string>? onControlSignal,
        [EnumeratorCancellation] CancellationToken ct = default
    )
    {
        _logger.LogDebug("Starting stream to AI service");
        var payload = BuildChatPayload(request);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, _settings.StreamEndpoint)
        {
            Content = JsonContent.Create(payload, options: JsonOpts),
        };
        httpRequest.Options.Set(AiConsentSubject.Key, new("chat", UserId: Guid.TryParse(request.UserId, out var consentUserId) ? consentUserId : null));
        AddInternalKeyHeader(httpRequest);

        using var response = await _httpClient.SendAsync(
            httpRequest,
            HttpCompletionOption.ResponseHeadersRead,
            ct
        );
        if (!response.IsSuccessStatusCode)
            ThrowForResponse(response);

        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
                break;

            // Señal interna de la fase 2 (controles): `event: control_signal`
            // + la siguiente línea `data:` se CONSUMEN aquí y viajan por el
            // callback — el paciente jamás las recibe. El resto del stream se
            // reenvía byte a byte.
            if (
                onControlSignal is not null
                && line.StartsWith("event: control_signal", StringComparison.Ordinal)
            )
            {
                var dataLine = await reader.ReadLineAsync(ct);
                if (dataLine is not null && dataLine.StartsWith("data: ", StringComparison.Ordinal))
                {
                    onControlSignal(dataLine["data: ".Length..]);
                }
                continue;
            }

            yield return new StreamChatChunk(line);
        }

        _logger.LogDebug("Stream completed");
    }

    public async Task<ProactiveMessageResult> ProactiveMessageAsync(
        Guid userId,
        string message,
        string agentTypeId = "base",
        string role = "bot",
        CancellationToken ct = default
    )
    {
        _logger.LogDebug("Injecting proactive message");

        // `thread_id` NO se envía: el AI Service resuelve el thread estable
        // `proactive-{userId}`. El payload respeta el contrato del endpoint
        // (user_id, agent_type_id, message, role) en snake_case.
        var payload = new
        {
            user_id = userId.ToString(),
            agent_type_id = string.IsNullOrWhiteSpace(agentTypeId) ? "base" : agentTypeId,
            message = AiPromptPrivacy.RedactKnownIdentifiers(message, userId.ToString()),
            role,
        };

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            _settings.ProactiveMessageEndpoint
        )
        {
            Content = JsonContent.Create(payload, options: JsonOpts),
        };
        AddInternalKeyHeader(httpRequest);

        using var response = await _httpClient.SendAsync(httpRequest, ct);
        if (!response.IsSuccessStatusCode)
            ThrowForResponse(response);

        var result = await response.Content.ReadFromJsonAsync<ProactiveMessageResponseJson>(
            JsonOpts,
            ct
        );
        _logger.LogDebug("AI service injected proactive message");
        return new ProactiveMessageResult(result!.ThreadId, result.MessageId);
    }

    public async Task<NudgeDraft?> DraftNudgeAsync(NudgeInput input, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/agents/nudges")
        {
            Content = JsonContent.Create(input, options: JsonOpts)
        };
        request.Options.Set(AiConsentSubject.Key, new("chat", UserId: input.UserId));
        AddInternalKeyHeader(request);
        using var response = await _httpClient.SendAsync(request, ct);
        return response.IsSuccessStatusCode
            ? await response.Content.ReadFromJsonAsync<NudgeDraft>(JsonOpts, ct) : null;
    }

    public async Task<ProactiveDeliveryResult> DeliverProactiveAsync(
        ProactiveDeliveryRequest request,
        CancellationToken ct = default
    )
    {
        // Contrato `extra="forbid"`: solo campos del catálogo, en snake_case.
        // Sin texto libre: el ai-service renderiza la plantilla y la valida.
        var payload = new
        {
            event_id = request.EventId.ToString(),
            user_id = request.UserId.ToString(),
            trigger = request.Trigger,
            language = request.Language,
            variables = request.Variables,
            reason_code = request.ReasonCode,
        };

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, _settings.ProactiveDeliverEndpoint)
        {
            Content = JsonContent.Create(payload, options: JsonOpts),
        };
        // Además del opt-in proactivo (comprobado antes en el job), el hilo de Vita exige el
        // consentimiento legal de chat vigente del destinatario: corre en background, sin HttpContext.
        httpRequest.Options.Set(AiConsentSubject.Key, new("chat", UserId: request.UserId));
        AddInternalKeyHeader(httpRequest);

        using var response = await _httpClient.SendAsync(httpRequest, ct);
        if (!response.IsSuccessStatusCode)
            ThrowForResponse(response);

        var result = await response.Content.ReadFromJsonAsync<ProactiveDeliveryResponseJson>(JsonOpts, ct)
            ?? throw new HttpRequestException("Respuesta vacía del ai-service en la entrega proactiva.");
        // Sin PII en logs: solo identificador del evento, disparador y decisión.
        _logger.LogInformation(
            "Entrega proactiva: event={EventId} trigger={Trigger} decision={Decision}",
            request.EventId, request.Trigger, result.Decision);
        return new ProactiveDeliveryResult(
            result.Decision, result.MessageId, result.Text, result.Reason, result.TemplateVersion);
    }

    public async Task<ChatFeedbackResponseDto> SendFeedbackAsync(
        ChatFeedbackRequestDto request,
        string userId,
        CancellationToken ct = default
    )
    {
        _logger.LogDebug(
            "Enviando feedback al AI service: Rating={Rating}",
            request.Rating
        );

        var payload = new
        {
            execution_id = request.ExecutionId,
            thread_id = request.ThreadId,
            rating = request.Rating,
            comment = request.Comment is null
                ? null
                : AiPromptPrivacy.Redact(request.Comment, userId, request.ThreadId),
            user_id = userId,
        };

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, _settings.FeedbackEndpoint)
        {
            Content = JsonContent.Create(payload, options: JsonOpts),
        };
        httpRequest.Options.Set(AiConsentSubject.Key, new("chat", UserId: Guid.TryParse(userId, out var consentUserId) ? consentUserId : null));
        AddInternalKeyHeader(httpRequest);

        using var response = await _httpClient.SendAsync(httpRequest, ct);
        if (!response.IsSuccessStatusCode)
            ThrowForResponse(response);

        var result = await response.Content.ReadFromJsonAsync<FeedbackResponseJson>(
            JsonOpts,
            cancellationToken: ct
        );
        if (result is null)
            throw new AiServiceException(
                (int)response.StatusCode,
                "El AI Service no devolvió una respuesta válida para el feedback."
            );

        return new ChatFeedbackResponseDto(
            result.ThreadId,
            result.Rating,
            result.ExperienceSaved,
            result.Outcome
        );
    }

    private static void ThrowForResponse(HttpResponseMessage response) =>
        throw new AiServiceException((int)response.StatusCode, "El servicio de IA no pudo procesar la solicitud.");

    /// <summary>
    /// Emite una sesión de voz (ElevenLabs) vía canal interno. El payload viaja
    /// snake_case (contrato pydantic del ai-service) y la respuesta se mapea al
    /// DTO de Application. Nunca se loguea el signed URL (credencial temporal
    /// del paciente).
    /// </summary>
    public async Task<VoiceSessionResponseDto> CreateVoiceSessionAsync(
        VoiceSessionInternalRequest request,
        CancellationToken ct = default
    )
    {
        _logger.LogDebug("Solicitando sesión de voz al AI service");

        var payload = new
        {
            user_id = request.UserId,
            patient_id = request.PatientId,
            thread_id = request.ThreadId,
            // Idioma de la app ('es' | 'en'): el ai-service deja el agente de
            // voz hablando ese idioma antes de emitir el signed URL. Null ⇒
            // se omite (JsonOpts omit-null) y el ai-service no toca la config.
            language = request.Language,
            supports_vita_voice = request.SupportsVitaVoice,
        };

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post,
            _settings.VoiceSessionEndpoint
        )
        {
            Content = JsonContent.Create(payload, options: JsonOpts),
        };
        httpRequest.Options.Set(AiConsentSubject.Key, new("voice", UserId: Guid.TryParse(request.UserId, out var consentUserId) ? consentUserId : null));
        AddInternalKeyHeader(httpRequest);

        using var response = await _httpClient.SendAsync(httpRequest, ct);
        if (!response.IsSuccessStatusCode)
            ThrowForResponse(response);

        var result = await response.Content.ReadFromJsonAsync<VoiceSessionResponseJson>(
            JsonOpts,
            cancellationToken: ct
        );
        if (result?.SignedUrl is null)
            throw new AiServiceException(
                (int)response.StatusCode,
                "El AI Service no devolvió un signed URL válido para la sesión de voz."
            );

        return new VoiceSessionResponseDto(
            result.SignedUrl,
            result.AgentId ?? string.Empty,
            result.ConversationId, result.ThreadId, result.SessionId, result.SessionToken,
            result.ExpiresAt, result.RuntimeMode ?? "legacy", RemainingSeconds: result.RemainingSeconds
        );
    }

    public async Task RevokeVoiceSessionAsync(string sessionId, string userId, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete,
            $"{_settings.VoiceSessionEndpoint.TrimEnd('/')}/{Uri.EscapeDataString(sessionId)}?user_id={Uri.EscapeDataString(userId)}");
        AddInternalKeyHeader(request);
        using var response = await _httpClient.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) ThrowForResponse(response);
    }

    public Task<ThreadStateResult> GetThreadStateAsync(
        string threadId,
        string userId,
        int? limit = null,
        int? before = null,
        CancellationToken ct = default
    )
        => GetThreadStateCoreAsync(threadId, userId, limit, before, false, false, ct);

    public Task<ThreadStateResult> GetThreadStateAsync(string threadId, string userId,
        int? limit, int? before, CancellationToken ct, bool supportsVita)
        => GetThreadStateCoreAsync(threadId, userId, limit, before, false, supportsVita, ct);

    public async Task<ThreadHistoryClearResult> ClearThreadHistoryAsync(
        string threadId, string userId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(_settings.InternalApiKey))
            throw new AiServiceException(503, "Canal interno de historial no configurado.");
        using var request = new HttpRequestMessage(HttpMethod.Delete,
            $"{_settings.ApiPrefix}/threads/{Uri.EscapeDataString(threadId)}/state?user_id={Uri.EscapeDataString(userId)}");
        request.Options.Set(AiConsentHttpHandler.ThreadHistoryDeletion, true);
        AddInternalKeyHeader(request);
        using var response = await _httpClient.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) ThrowForResponse(response);
        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new AiServiceException(502, "Limpieza de historial sin confirmación válida.");

        ThreadHistoryClearResponseJson? result;
        try
        {
            result = await response.Content.ReadFromJsonAsync<ThreadHistoryClearResponseJson>(JsonOpts, ct);
        }
        catch (JsonException)
        {
            throw new AiServiceException(502, "Confirmación de limpieza de historial inválida.");
        }
        if (result is null || result.ThreadId != threadId || result.HistoryRevision is null or < 0
            || result.ClearedAt is null || result.ResetReason is not ("manual" or "monthly"))
            throw new AiServiceException(502, "Confirmación de limpieza de historial incompleta.");

        return new(result.ThreadId, result.HistoryRevision.Value, result.ClearedAt.Value, result.ResetReason);
    }

    public Task<ThreadStateResult> GetThreadStateWithVoiceSyncAsync(string threadId, string userId,
        int? limit = null, int? before = null, CancellationToken ct = default)
        => GetThreadStateCoreAsync(threadId, userId, limit, before, true, false, ct);

    public Task<ThreadStateResult> GetThreadStateWithVoiceSyncAsync(string threadId, string userId,
        int? limit, int? before, CancellationToken ct, bool supportsVita)
        => GetThreadStateCoreAsync(threadId, userId, limit, before, true, supportsVita, ct);

    private async Task<ThreadStateResult> GetThreadStateCoreAsync(string threadId, string userId,
        int? limit, int? before, bool syncVoice, bool supportsVita, CancellationToken ct)
    {
        // Proxy de lectura del historial de un thread (canal interno). El AI
        // Service aísla el thread por user_id (`{user_id}::{thread_id}`) y
        // exige X-Internal-Key — el frontend jamás lo conoce.
        var url =
            $"{_settings.ApiPrefix}/threads/{Uri.EscapeDataString(threadId)}/state?user_id={Uri.EscapeDataString(userId)}";

        // Paginación desde el más reciente: `limit` y `before` solo viajan
        // cuando tienen valor (el AI Service aplica sus defaults: limit=10).
        // Formato invariante para no depender de la cultura del proceso.
        if (limit is not null)
            url += $"&limit={limit.Value.ToString(CultureInfo.InvariantCulture)}";
        if (before is not null)
            url += $"&before={before.Value.ToString(CultureInfo.InvariantCulture)}";
        if (syncVoice) url += "&sync_voice=true";
        if (supportsVita) url += "&supports_vita=true";

        using var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
        if (syncVoice)
            httpRequest.Options.Set(AiConsentSubject.Key, new("chat",
                UserId: Guid.TryParse(userId, out var syncOwner) ? syncOwner : null,
                RequireRecipientConsent: true, RequireVoiceConsent: true));
        AddInternalKeyHeader(httpRequest);

        using var response = await _httpClient.SendAsync(httpRequest, ct);
        if (!response.IsSuccessStatusCode)
            ThrowForResponse(response);

        var result = await response.Content.ReadFromJsonAsync<ThreadStateResponseJson>(
            JsonOpts,
            ct
        );
        if (result is null)
            return new ThreadStateResult(threadId, 0, null, []);

        // `messages`, `has_more` y `next_cursor` son aditivos: un ai-service
        // anterior no los envía y se degradan a lista vacía / false / null sin
        // romper el resumen. El orden del thread, el cap de 100 visibles y el
        // cálculo del cursor los garantiza el AI Service.
        return new ThreadStateResult(
            result.ThreadId,
            result.MessageCount,
            result.LastMessage,
            result.Messages?.Select(m => new ThreadMessageResult(m.Role, m.Text, m.MessageId,
                m.Channel, m.Status, m.Revision, m.Source, m.VoiceSessionId,
                m.ProviderMessageId, m.SourceEventId, m.ExecutionId)).ToList() ?? [],
            result.HasMore,
            result.NextCursor, result.VoiceSyncStatus,
            result.HistoryRevision, result.ClearedAt, result.ResetReason
        );
    }

    public async Task<LabExamAiResponse> ExtractLabMetricsAsync(
        Guid patientId,
        Guid batchId,
        Stream fileStream,
        string fileName,
        string contentType,
        string? threadId = null,
        CancellationToken ct = default
    )
    {
        _logger.LogInformation("Extracting lab metrics via AI service");

        using var content = new MultipartFormDataContent();

        var streamContent = new StreamContent(fileStream);
        var mediaType = string.IsNullOrWhiteSpace(contentType)
            ? "application/octet-stream"
            : contentType.Split(';')[0].Trim();
        streamContent.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        var isPdf = fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase);
        content.Add(streamContent, "file", isPdf ? "exam.pdf" : "exam.bin");

        // El AI Service anterior a AWA-158 exige estos campos aunque no los usa. Se
        // envían UUID aleatorios de un solo uso para no depender del orden de despliegue.
        content.Add(new StringContent(Guid.NewGuid().ToString()), "patient_id");
        content.Add(new StringContent(Guid.NewGuid().ToString()), "batch_id");

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, _settings.LabExamEndpoint)
        {
            Content = content,
        };
        httpRequest.Options.Set(AiConsentSubject.Key, new("lab", PatientId: patientId));
        AddInternalKeyHeader(httpRequest);

        using var response = await _httpClient.SendAsync(httpRequest, ct);
        if (!response.IsSuccessStatusCode)
        {
            ThrowForResponse(response);
        }

        var result = await response.Content.ReadFromJsonAsync<LabExamAiResponse>(JsonOpts, ct);
        if (result is null)
        {
            throw new AiServiceException(
                (int)response.StatusCode,
                "El AI Service no devolvió una respuesta válida para el examen de laboratorio."
            );
        }

        return result;
    }

    /// <summary>
    /// Narración empática best-effort (R7/R11/R12). El timeout propio
    /// (<see cref="AiServiceSettings.LabExamNarrationTimeoutSeconds"/>) se aplica
    /// con un CTS enlazado al token del caller; el timeout global del HttpClient
    /// (120 s) queda como cota externa. Cualquier fallo degrada a cadena vacía:
    /// el upload NUNCA se rompe por narración ni dispara compensación S3.
    /// </summary>
    public async Task<string> NarrateLabExamAsync(
        Guid patientId,
        Guid batchId,
        IReadOnlyList<LabExamAiMetricDto> metrics,
        IReadOnlyDictionary<string, MetricEvolution> previousMeasurements,
        string? language,
        CancellationToken ct = default
    )
    {
        var payload = new LabExamNarrateRequest(metrics, previousMeasurements, language);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(_settings.LabExamNarrationTimeoutSeconds));
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var httpRequest = new HttpRequestMessage(
                HttpMethod.Post,
                _settings.NarrateEndpoint
            )
            {
                Content = JsonContent.Create(payload, options: JsonOpts),
            };
            httpRequest.Options.Set(AiConsentSubject.Key, new("lab", PatientId: patientId));
            AddInternalKeyHeader(httpRequest);

            using var response = await _httpClient.SendAsync(httpRequest, linkedCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                ThrowForResponse(response);
            }

            var result = await response.Content.ReadFromJsonAsync<NarrateResponseJson>(
                JsonOpts,
                cancellationToken: linkedCts.Token
            );

            return result?.EmpatheticMessage?.Trim() ?? string.Empty;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Fallo de narración ≠ fallo de ai-service (spec R12): se registra y
            // se devuelve vacío para que el handler use el summary.
            _logger.LogWarning(
                "Lab exam narration unavailable: ErrorType={ErrorType} LatencyMs={LatencyMs}",
                ex.GetType().Name,
                stopwatch.ElapsedMilliseconds
            );
            return string.Empty;
        }
    }

    private SseEvent? ParseSseEvent(StreamChatChunk chunk)
    {
        var line = chunk.RawData;

        if (line.StartsWith("event: start", StringComparison.Ordinal))
            return new SseEvent(SseEventType.Start);

        if (line.StartsWith("data: ", StringComparison.Ordinal))
        {
            var data = line["data: ".Length..];

            if (data == "{}")
                return new SseEvent(SseEventType.Start);

            try
            {
                if (data.Contains("\"thread_id\""))
                {
                    var done = ParseJson<DoneJson>(data);
                    return new SseEvent(SseEventType.Done, ThreadId: done?.ThreadId);
                }
                if (data.Contains("\"node\""))
                {
                    var node = ParseJson<NodeJson>(data);
                    return new SseEvent(SseEventType.Node, Node: node?.Node);
                }
                if (data.Contains("\"token\""))
                {
                    var msg = ParseJson<MessageJson>(data);
                    if (msg?.Type == "token")
                        return new SseEvent(SseEventType.Token, Content: msg.Content);
                }
            }
            catch (JsonException)
            {
                _logger.LogWarning("Error parsing SSE data");
            }
        }

        return null;
    }

    private T? ParseJson<T>(string data)
    {
        return JsonSerializer.Deserialize<T>(data, JsonOpts);
    }

    // El contrato del ai-service responde `answer`, `thread_id`,
    // `execution_id`, `agent` y `suggestions` (snake_case), no
    // `reply`/`threadId` (camelCase Web defaults). Si el ai-service omite
    // `suggestions`, queda null (los CTA son opcionales).
    private record ChatResponseJson(
        [property: JsonPropertyName("answer")] string Reply,
        [property: JsonPropertyName("thread_id")] string ThreadId,
        [property: JsonPropertyName("execution_id")] string? ExecutionId = null,
        [property: JsonPropertyName("agent")] string? Agent = null,
        [property: JsonPropertyName("suggestions")]
            IReadOnlyList<ChatSuggestion>? Suggestions = null,
        [property: JsonPropertyName("control_signal")] string? ControlSignal = null,
        [property: JsonPropertyName("actions")] IReadOnlyList<CoppAddresd.Application.Features.Agents.Vita.VitaActionDto>? Actions = null,
        [property: JsonPropertyName("sources")] JsonElement? Sources = null,
        [property: JsonPropertyName("data_sources")] JsonElement? DataSources = null,
        [property: JsonPropertyName("version_id")] string? VersionId = null,
        [property: JsonPropertyName("attachments")] IReadOnlyList<ChatAttachment>? Attachments = null
    );

    private record DoneJson(string ThreadId);

    private record NodeJson(string Node);

    private record MessageJson(string Type, string? Content);

    // Contrato del ai-service para generación de planes: `type` + `plan`
    // (snake_case). El plan es JSON crudo (JsonElement) para no acoplarse al
    // shape de los DTOs de creación del módulo Wellness.
    private sealed record GeneratePlanResponseJson(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("plan")] JsonElement Plan
    );

    // Contrato del endpoint de inyección proactiva: `thread_id` + `message_id`
    // (snake_case).
    // Contrato de `/internal/agents/proactive/deliver`: decision sent|blocked|duplicate.
    private sealed record ProactiveDeliveryResponseJson(
        [property: JsonPropertyName("decision")] string Decision,
        [property: JsonPropertyName("message_id")] string? MessageId,
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("reason")] string? Reason,
        [property: JsonPropertyName("template_version")] string? TemplateVersion
    );

    private sealed record ProactiveMessageResponseJson(
        [property: JsonPropertyName("thread_id")] string ThreadId,
        [property: JsonPropertyName("message_id")] string MessageId
    );

    // Contrato del AI Service para el estado de un thread: `thread_id`,
    // `message_count`, `last_message` y —de forma aditiva— `messages`
    // (role + text, últimos 100 visibles), `has_more` y `next_cursor`
    // (paginación desde el más reciente). Un ai-service anterior omite los
    // campos aditivos: `messages` degrada a lista vacía y `has_more`/
    // `next_cursor` a false/null.
    private sealed record ThreadStateResponseJson(
        [property: JsonPropertyName("thread_id")] string ThreadId,
        [property: JsonPropertyName("message_count")] int MessageCount,
        [property: JsonPropertyName("last_message")] string? LastMessage,
        [property: JsonPropertyName("messages")] IReadOnlyList<ThreadMessageJson>? Messages = null,
        [property: JsonPropertyName("has_more")] bool HasMore = false,
        [property: JsonPropertyName("next_cursor")] int? NextCursor = null,
        [property: JsonPropertyName("voice_sync_status")] string? VoiceSyncStatus = null,
        [property: JsonPropertyName("history_revision")] long HistoryRevision = 0,
        [property: JsonPropertyName("cleared_at")] DateTimeOffset? ClearedAt = null,
        [property: JsonPropertyName("reset_reason")] string? ResetReason = null
    );

    private sealed record ThreadHistoryClearResponseJson(
        [property: JsonPropertyName("thread_id")] string? ThreadId,
        [property: JsonPropertyName("history_revision")] long? HistoryRevision,
        [property: JsonPropertyName("cleared_at")] DateTimeOffset? ClearedAt,
        [property: JsonPropertyName("reset_reason")] string? ResetReason);

    // Mensaje visible del thread según el contrato del AI Service.
    private sealed record ThreadMessageJson(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("message_id")] string? MessageId = null,
        [property: JsonPropertyName("channel")] string Channel = "text",
        [property: JsonPropertyName("status")] string Status = "final",
        [property: JsonPropertyName("revision")] int Revision = 1,
        [property: JsonPropertyName("source")] string? Source = null,
        [property: JsonPropertyName("voice_session_id")] string? VoiceSessionId = null,
        [property: JsonPropertyName("provider_message_id")] string? ProviderMessageId = null,
        [property: JsonPropertyName("source_event_id")] long? SourceEventId = null,
        [property: JsonPropertyName("execution_id")] string? ExecutionId = null
    );

    // Contrato del endpoint de feedback: eco del thread/rating más si la
    // adaptive memory guardó una experiencia (snake_case).
    private sealed record FeedbackResponseJson(
        [property: JsonPropertyName("thread_id")] string ThreadId,
        [property: JsonPropertyName("rating")] int Rating,
        [property: JsonPropertyName("experience_saved")] bool ExperienceSaved = false,
        [property: JsonPropertyName("outcome")] string? Outcome = null
    );

    // Contrato del endpoint de narración: `empathetic_message` (snake_case). Un
    // ai-service anterior no expone el endpoint (404) o puede omitir el campo;
    // ambos casos degradan a cadena vacía en NarrateLabExamAsync.
    private sealed record NarrateResponseJson(
        [property: JsonPropertyName("empathetic_message")] string? EmpatheticMessage = null
    );

    // Contrato del endpoint de sesiones de voz: signed_url + agent_id +
    // conversation_id opcional (snake_case, contrato pydantic del ai-service).
    private sealed record VoiceSessionResponseJson(
        [property: JsonPropertyName("signed_url")] string? SignedUrl,
        [property: JsonPropertyName("agent_id")] string? AgentId,
        [property: JsonPropertyName("conversation_id")] string? ConversationId = null,
        [property: JsonPropertyName("thread_id")] string? ThreadId = null,
        [property: JsonPropertyName("session_id")] string? SessionId = null,
        [property: JsonPropertyName("session_token")] string? SessionToken = null,
        [property: JsonPropertyName("expires_at")] DateTimeOffset? ExpiresAt = null,
        [property: JsonPropertyName("runtime_mode")] string? RuntimeMode = null,
        [property: JsonPropertyName("remaining_seconds")] int? RemainingSeconds = null
    );
}
