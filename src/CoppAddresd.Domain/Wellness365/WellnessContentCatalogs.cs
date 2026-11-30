namespace CoppAddresd.Domain.Wellness365;

public sealed record WellnessFoodCatalog(
    IReadOnlyDictionary<string, WellnessFood> Foods, IReadOnlyDictionary<string, string[]> Alternatives);

public sealed record WellnessExerciseEntry(WellnessExerciseDefinition Definition, WellnessExerciseGuide Guide,
    WellnessText Description, string? SlotOf = null);

public sealed record WellnessExerciseCatalog(IReadOnlyDictionary<string, WellnessExerciseEntry> Exercises)
{
    public WellnessExerciseEntry ForSlot(string id) => Exercises.Values
        .Where(entry => entry.SlotOf == id).OrderBy(entry => entry.Definition.Id, StringComparer.Ordinal)
        .FirstOrDefault() ?? Exercises[id];
}
