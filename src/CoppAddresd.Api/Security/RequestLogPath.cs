namespace CoppAddresd.Api.Security;

/// <summary>Elimina identificadores de las rutas que se usan en logs y respuestas de error.</summary>
public static class RequestLogPath
{
    internal static bool IsAiRequest(PathString path) =>
        path.StartsWithSegments("/api/v1/chat")
        || path.StartsWithSegments("/api/v1/threads")
        || path.StartsWithSegments("/api/v1/lab-exams")
        || path.StartsWithSegments("/api/v1/foodai")
        || path.StartsWithSegments("/api/v1/vita/attachments")
        || path.StartsWithSegments("/api/v1/internal/vita/voice")
        || path.StartsWithSegments("/internal/voice");

    public static string Redact(PathString path)
    {
        if (path.StartsWithSegments("/api/v1/threads", out var thread) && thread.HasValue)
            return "/api/v1/threads/[redacted]";
        if (path.StartsWithSegments("/api/v1/chat/voice/session", out var voice) && voice.HasValue)
            return "/api/v1/chat/voice/session/[redacted]";
        if (path.StartsWithSegments("/api/v1/foodai/analyses", out var analysis) && analysis.HasValue)
            return "/api/v1/foodai/analyses/[redacted]";
        return path.StartsWithSegments("/api/v1/sos/maps")
        ? "/api/v1/sos/maps/[redacted]"
        : path.StartsWithSegments("/api/v1/s") ? "/api/v1/s/[redacted]"
        : path.StartsWithSegments("/api/v1/vita/attachments", out var suffix) && suffix.HasValue
            ? "/api/v1/vita/attachments/[redacted]"
            : path.StartsWithSegments("/v1/people", out var motor) && motor.HasValue
                ? "/v1/people/[redacted]"
                : path.StartsWithSegments("/api/v1/people", out var calendar) && calendar.HasValue
                    ? "/api/v1/people/[redacted]"
                    : path.ToString();
    }
}
