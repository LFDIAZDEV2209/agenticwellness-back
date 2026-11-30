using System.Text.Json;
using CoppAddresd.Domain.Wellness365;

namespace CoppAddresd.Application.Features.Motor365;

/// <summary>Reconstruye la referencia desde la semilla editorial, con respaldo v5.2 por código.</summary>
public sealed class MotorCatalogReference(IMotorCatalogStore items)
{
    public async Task<JsonElement> ReadAsync(string kind, CancellationToken ct)
    {
        switch (kind)
        {
            case MotorContentBundles.Food:
            {
                var reference = WellnessNutrition.ReferenceCatalog();
                var foods = new Dictionary<string, WellnessFood>(reference.Foods, StringComparer.Ordinal);
                foreach (var row in await items.ReadSeededAsync(kind, foods.Keys.ToArray(), ct))
                    foods[row.Code] = MotorCatalogEditor.Deserialize(row.ContentJson).Food!.Nutrition;
                return JsonSerializer.SerializeToElement(reference with { Foods = foods }, JsonSerializerOptions.Web);
            }
            case MotorContentBundles.Exercise:
            {
                var reference = WellnessExercise.ReferenceCatalog();
                var exercises = new Dictionary<string, WellnessExerciseEntry>(reference.Exercises, StringComparer.Ordinal);
                foreach (var row in await items.ReadSeededAsync(kind, exercises.Keys.ToArray(), ct))
                    exercises[row.Code] = MotorCatalogEditor.Deserialize(row.ContentJson).Exercise!.Exercise;
                return JsonSerializer.SerializeToElement(reference with { Exercises = exercises }, JsonSerializerOptions.Web);
            }
            default:
                throw new MotorException("catalog_not_found");
        }
    }
}
