using System.Text.Json;
using CoppAddresd.Domain.Entities.Analytics;

namespace CoppAddresd.Application.Features.Analytics;

public static class PilotAnalyticsBatch
{
    public const int MaxEvents = 50;

    private static readonly HashSet<string> Undimensioned =
    [
        "registro_iniciado", "registro_completado", "objetivo_elegido", "plan_generado",
        "protocolo_completado", "cofre_abierto", "bateria_pregunta_mostrada",
        "bateria_completada", "sync_apple_ok", "sync_apple_error",
        "sos_activado", "racha_perdida", "nivel_subido",
    ];

    private static readonly HashSet<string> Steps =
        ["nutrition", "exercise", "hydration", "sleep", "fasting", "supplements", "mindfulness", "vitals"];
    private static readonly HashSet<string> MeasurementTypes =
        ["weight", "waist", "blood_pressure", "heart_rate", "glucose", "spo2", "temperature", "body_fat", "steps", "sleep"];
    private static readonly HashSet<string> Sources = ["manual", "apple_health", "health_connect", "ble", "vita"];
    private static readonly HashSet<string> Modules =
        ["wellness", "nutrition", "exercise", "sleep", "vitals", "batteries"];

    public static IReadOnlyList<PilotAnalyticsEvent>? Parse(
        JsonElement body, string subject, DateTimeOffset now)
    {
        if (!HasOnlyFields(body, "events") ||
            !body.TryGetProperty("events", out var events) ||
            events.ValueKind != JsonValueKind.Array ||
            events.GetArrayLength() is < 1 or > MaxEvents)
            return null;

        var result = new List<PilotAnalyticsEvent>(events.GetArrayLength());
        foreach (var item in events.EnumerateArray())
        {
            var parsed = ParseEvent(item, subject, now);
            if (parsed is null)
                return null;

            result.Add(parsed);
        }

        return result;
    }

    private static PilotAnalyticsEvent? ParseEvent(JsonElement item, string subject, DateTimeOffset now)
    {
        if (!HasOnlyFields(item, "eventId", "name", "occurredAt", "properties") ||
            ReadString(item, "eventId") is not { } idText ||
            !Guid.TryParseExact(idText, "D", out var id) || id.Version != 4 ||
            (id.Variant & 0b1100) != 0b1000 ||
            !item.TryGetProperty("occurredAt", out var timestamp) ||
            timestamp.ValueKind != JsonValueKind.String ||
            !timestamp.GetString()!.EndsWith('Z') ||
            !timestamp.TryGetDateTimeOffset(out var occurredAt) ||
            occurredAt.Year < 2020 || occurredAt > now.AddMinutes(5) ||
            ReadString(item, "name") is not { } name)
            return null;

        // PostgreSQL preserva microsegundos. La clave usa siempre esa precisión.
        var utc = occurredAt.UtcDateTime;
        var result = new PilotAnalyticsEvent(
            subject, id, utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerMicrosecond)), name, null, null, null, null);

        var hasProperties = item.TryGetProperty("properties", out var properties);
        if (Undimensioned.Contains(name))
            return !hasProperties || HasOnlyFields(properties) ? result : null;

        return name switch
        {
            "paso_completado" when HasOnlyFields(properties, "paso") &&
                ReadString(properties, "paso") is { } step && Steps.Contains(step) => result with { Step = step },
            "medicion_registrada" when HasOnlyFields(properties, "tipo", "origen") &&
                ReadString(properties, "tipo") is { } type && MeasurementTypes.Contains(type) &&
                ReadString(properties, "origen") is { } source && Sources.Contains(source) =>
                result with { MeasurementType = type, Source = source },
            "ia_consulta" when HasOnlyFields(properties, "modulo") &&
                ReadString(properties, "modulo") is { } module && Modules.Contains(module) => result with { Module = module },
            _ => null,
        };
    }

    private static string? ReadString(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool HasOnlyFields(JsonElement element, params string[] allowed)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return false;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        return element.EnumerateObject().All(p => allowed.Contains(p.Name, StringComparer.Ordinal) && seen.Add(p.Name));
    }
}
