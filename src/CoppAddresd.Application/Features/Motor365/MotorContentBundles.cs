using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CoppAddresd.Domain.Wellness365;

namespace CoppAddresd.Application.Features.Motor365;

internal static class MotorContentBundles
{
    internal const string Food = "food-catalog";
    internal const string Exercise = "exercise-catalog";
    internal const string Legal = "legal-notices";
    private static readonly JsonSerializerOptions Strict = new(JsonSerializerOptions.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
    };
    private static readonly IReadOnlyDictionary<string, WellnessText> ReferenceNotices = new Dictionary<string, WellnessText>
    {
        ["diet"] = new("Plan general de alimentación, solo informativo. Antes de cambiar tu alimentación, consulta a un profesional de la salud.",
            "This is a general meal plan for information only. Consult a healthcare professional before changing your diet."),
        ["exercise"] = new("Contenido general de bienestar. Antes de empezar o cambiar tu rutina de ejercicio, consulta a un profesional de la salud. Si sientes dolor intenso o mareo, detén la actividad.",
            "This is general wellness content. Consult a healthcare professional before starting or changing your exercise routine. Stop if you feel severe pain or dizziness."),
        ["vitals"] = new("Tus registros son informativos y no reemplazan la orientación de un profesional de la salud. Consúltalo ante cualquier duda.",
            "Your records are informational and do not replace guidance from a healthcare professional. Consult one with any concerns."),
    };

    internal sealed record LegalBundle(IReadOnlyDictionary<string, WellnessText> Notices);
    private sealed record FoodPatch(Dictionary<string, WellnessFood>? Foods = null, Dictionary<string, string[]>? Alternatives = null);
    private sealed record ExercisePatch(Dictionary<string, WellnessExerciseEntry>? Exercises = null);

    internal static string Area(string kind) => kind switch
    {
        Food => "nutrition", Exercise => "exercise", Legal => "legal", _ => throw new MotorException("draft_not_found")
    };

    internal static JsonElement Baseline(string kind) => kind switch
    {
        Food => JsonSerializer.SerializeToElement(WellnessNutrition.ReferenceCatalog(), Strict),
        Exercise => JsonSerializer.SerializeToElement(WellnessExercise.ReferenceCatalog(), Strict),
        Legal => JsonSerializer.SerializeToElement(new LegalBundle(ReferenceNotices), Strict),
        _ => throw new MotorException("draft_not_found")
    };

    internal static string Apply(string kind, JsonElement current, JsonElement patch)
    {
        if (patch.ValueKind != JsonValueKind.Object || !UniqueFields(patch)) throw Invalid();
        try
        {
            return kind switch
            {
                Food => JsonSerializer.Serialize(Foods(current.Deserialize<WellnessFoodCatalog>(Strict)!,
                    patch.Deserialize<FoodPatch>(Strict)!), Strict),
                Exercise => JsonSerializer.Serialize(Exercises(current.Deserialize<WellnessExerciseCatalog>(Strict)!,
                    patch.Deserialize<ExercisePatch>(Strict)!), Strict),
                Legal => JsonSerializer.Serialize(Notices(current.Deserialize<LegalBundle>(Strict)!,
                    patch.Deserialize<LegalBundle>(Strict)!), Strict),
                _ => throw new MotorException("draft_not_found")
            };
        }
        catch (JsonException) { throw Invalid(); }
    }

    private static WellnessFoodCatalog Foods(WellnessFoodCatalog current, FoodPatch patch)
    {
        var foods = new Dictionary<string, WellnessFood>(current.Foods, StringComparer.Ordinal);
        var alternatives = new Dictionary<string, string[]>(current.Alternatives, StringComparer.Ordinal);
        var groups = WellnessNutrition.Catalog.Values.Select(x => x.Group).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, food) in patch.Foods ?? [])
        {
            if (!Id(id) || food is null || !Text(food.Es, 140) || !Text(food.En, 140) ||
                !Unit(food.UnitEs, food.UnitGrams) || !Unit(food.UnitEn, food.UnitGrams) || !groups.Contains(food.Group) ||
                !Within(food.Kcal, 1, 900) || !Within(food.Protein, 0, 100) ||
                !Within(food.Carbs, 0, 100) || !Within(food.Fat, 0, 100) ||
                food.Protein + food.Carbs + food.Fat > 105 ||
                Math.Abs(food.Kcal - (4 * food.Protein + 4 * food.Carbs + 9 * food.Fat)) > Math.Max(45, food.Kcal * .35) ||
                food.FiberG is { } fiber && (!Within(fiber, 0, 100) || fiber > food.Carbs) ||
                food.UnitGrams is < 0 or > 500 || food.MaxGrams is < 1 or > 1000 ||
                food.MaxGrams is { } cap && cap < food.UnitGrams ||
                foods.TryGetValue(id, out var existing) && existing.Group != food.Group)
                throw Invalid();
            foods[id] = food;
        }
        foreach (var (id, list) in patch.Alternatives ?? [])
        {
            if (!WellnessNutrition.Catalog.ContainsKey(id) || list is null || list.Length > 8 ||
                list.Distinct(StringComparer.Ordinal).Count() != list.Length ||
                list.Any(option => option is null || option == id || !foods.TryGetValue(option, out var food)
                    || food.Group != foods[id].Group))
                throw Invalid();
            alternatives[id] = list;
        }
        var catalog = new WellnessFoodCatalog(foods, alternatives);
        if (foods.Count > 500 || !WellnessNutrition.SupportsDietaryTemplates(catalog)) throw Invalid();
        return catalog;
    }

    private static WellnessExerciseCatalog Exercises(WellnessExerciseCatalog current, ExercisePatch patch)
    {
        var items = new Dictionary<string, WellnessExerciseEntry>(current.Exercises, StringComparer.Ordinal);
        foreach (var (id, entry) in patch.Exercises ?? [])
        {
            if (!Id(id) || entry?.Definition is not { } definition || definition.Id != id ||
                entry.Guide is null || !Instructions(entry.Guide.Es) || !Instructions(entry.Guide.En) ||
                !Bilingual(entry.Description, 1600) || !Text(definition.Name, 140) || !Text(definition.How, 1600) ||
                !Text(definition.Icon, 40))
                throw Invalid();
            var existing = items.GetValueOrDefault(id);
            var isReference = WellnessExercise.Catalog.ContainsKey(id);
            if (entry.Pool is not null)
            {
                // AWA-252: ejercicio de fuerza nuevo que amplía la rotación de su grupo.
                if (isReference || entry.SlotOf is not null || entry.Pool is not ("push" or "pull" or "legs" or "core") ||
                    entry.UnlockWeek is not (>= 1 and <= 52) || definition.Category != "Fuerza" ||
                    definition.Impact is not ("bajo" or "medio") || definition.MinimumLevel is < 0 or > 3 ||
                    existing is not null && existing.Pool != entry.Pool)
                    throw Invalid();
                items[id] = entry;
                continue;
            }
            if (entry.UnlockWeek is not null || existing?.Pool is not null) throw Invalid();
            var source = isReference ? id : entry.SlotOf;
            if ((isReference && entry.SlotOf is not null) || source is null ||
                !WellnessExercise.Catalog.TryGetValue(source, out var reference) ||
                (existing is not null && existing.SlotOf != entry.SlotOf) || reference.Category != definition.Category ||
                reference.Impact != definition.Impact || reference.MinimumLevel != definition.MinimumLevel)
                throw Invalid();
            items[id] = entry;
        }
        if (items.Count > 200 ||
            items.Values.Where(x => x.SlotOf is not null).GroupBy(x => x.SlotOf).Any(group => group.Count() > 1))
            throw Invalid();
        return new(items);
    }

    private static LegalBundle Notices(LegalBundle current, LegalBundle patch)
    {
        if (patch.Notices is null) throw Invalid();
        var notices = new Dictionary<string, WellnessText>(current.Notices, StringComparer.Ordinal);
        foreach (var (key, notice) in patch.Notices)
        {
            if (!ReferenceNotices.ContainsKey(key) || !Bilingual(notice, 2000)) throw Invalid();
            notices[key] = notice;
        }
        return new(notices);
    }

    private static bool Instructions(WellnessExerciseInstructions? value) =>
        value is not null && Text(value.Name, 140) && value.Steps is { Count: > 0 and <= 18 } &&
        value.Steps.All(step => Text(step, 500)) && Text(value.Breathing, 600) &&
        Text(value.CommonMistakes, 600) && Text(value.Easier, 600) && Text(value.Harder, 600);
    private static bool Bilingual(WellnessText? text, int max) => text is not null && Text(text.Es, max) && Text(text.En, max);
    private static bool Text(string? text, int max) => !string.IsNullOrWhiteSpace(text) && text.Length <= max;
    private static bool Unit(string? text, int grams) => grams == 0 ? text is { Length: <= 60 } : Text(text, 60);
    private static bool Within(double value, double min, double max) => double.IsFinite(value) && value >= min && value <= max;
    private static bool Id(string id) => id.Length is > 0 and <= 60 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static MotorException Invalid() => new("invalid_parameters");

    private static bool UniqueFields(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().All(UniqueFields);
        if (value.ValueKind != JsonValueKind.Object) return true;
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return value.EnumerateObject().All(field => fields.Add(field.Name) && UniqueFields(field.Value));
    }

    // JSONB puede reordenar claves. Los arreglos conservan el orden como parte de la revisión.
    internal static string Hash(string kind, string area, string engine, string json)
    {
        using var parsed = JsonDocument.Parse(json);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(kind);
            writer.WriteStringValue(area);
            writer.WriteStringValue(engine);
            WriteCanonical(writer, parsed.RootElement);
            writer.WriteEndArray();
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream.ToArray()));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var field in value.EnumerateObject().OrderBy(field => field.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(field.Name);
                    WriteCanonical(writer, field.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.Number:
                writer.WriteNumberValue(value.GetDouble());
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
