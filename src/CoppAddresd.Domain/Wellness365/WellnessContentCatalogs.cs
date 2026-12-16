using System.Text.Json.Serialization;

namespace CoppAddresd.Domain.Wellness365;

public sealed record WellnessFoodCatalog(
    IReadOnlyDictionary<string, WellnessFood> Foods, IReadOnlyDictionary<string, string[]> Alternatives);

// AWA-252: con Pool y UnlockWeek, un ejercicio nuevo se suma a la rotación de fuerza
// (push, pull, legs o core). Solo existe si un catálogo publicado lo incluye.
public sealed record WellnessExerciseEntry(WellnessExerciseDefinition Definition, WellnessExerciseGuide Guide,
    WellnessText Description, string? SlotOf = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Pool = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? UnlockWeek = null);

public sealed record WellnessExerciseCatalog(IReadOnlyDictionary<string, WellnessExerciseEntry> Exercises)
{
    public WellnessExerciseEntry ForSlot(string id) => Exercises.Values
        .Where(entry => entry.SlotOf == id).OrderBy(entry => entry.Definition.Id, StringComparer.Ordinal)
        .FirstOrDefault() ?? Exercises[id];
}
