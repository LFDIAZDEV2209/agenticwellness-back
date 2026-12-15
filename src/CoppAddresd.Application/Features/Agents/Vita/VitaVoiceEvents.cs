namespace CoppAddresd.Application.Features.Agents.Vita;

/// <summary>Etapa técnica de un turno de voz. Solo códigos del catálogo de AI, nunca frases ni valores.</summary>
public sealed record VitaVoiceEvent(Guid Id, string Stage, string Code, int Seq = 0, string? Reason = null,
    int? ElapsedMs = null, string? Screen = null, string? Tool = null, int? Amount = null)
{
    /// <summary>Evento nuevo con su identificador. La duración se acota a lo que admite AI.</summary>
    public static VitaVoiceEvent New(string stage, string code, int seq = 0, string? reason = null,
        double? elapsedMs = null, string? screen = null, string? tool = null) =>
        new(Guid.NewGuid(), stage, code, seq, reason,
            elapsedMs is { } ms ? (int)Math.Clamp(ms, 0, 3_600_000) : null, screen, tool);
}

/// <summary>
/// Eventos de una sesión. La identifica el contexto firmado que recibió el proxy o el par de sesión y
/// titular; AI comprueba ambos. El contexto firmado solo vive en memoria hasta el envío.
/// </summary>
public sealed record VitaVoiceEventBatch(string Source, IReadOnlyList<VitaVoiceEvent> Events,
    string? SessionToken = null, string? SessionId = null, Guid? UserId = null, int? ProviderTurn = null,
    string? Release = null)
{
    /// <summary>Commit o versión numérica, como exige AI: un texto libre no cabe.</summary>
    public const string ReleasePattern = @"(?:[0-9a-f]{7,40}|[0-9]{1,4}(?:\.[0-9]{1,6}){1,3}(?:\+[0-9]{1,8})?)";
}

/// <summary>Registro de mejor esfuerzo: no espera, no lanza y puede descartar.</summary>
public interface IVitaVoiceEvents
{
    void Emit(VitaVoiceEventBatch batch);
}
