using System.Text.Json;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Domain.Wellness365;
using CoppAddresd.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.IntegrationTests;

public sealed partial class MotorCatalogPostgresTests
{
    private const string ExerciseKind = "exercise-catalog";

    [NutritionPostgresFact]
    public async Task LaSemillaDePostgresGeneraPlanesAnualesIdenticosBytePorByte()
    {
        await using var db = Context();
        var store = new MotorCatalogStore(db);
        Assert.Equal(WellnessNutrition.Catalog.Count,
            (await store.ReadSeededAsync(FoodKind, WellnessNutrition.Catalog.Keys.ToArray(), default)).Count);
        Assert.Equal(WellnessExercise.Catalog.Count,
            (await store.ReadSeededAsync(ExerciseKind, WellnessExercise.Catalog.Keys.ToArray(), default)).Count);

        var reference = new MotorCatalogReference(store);
        var foods = (await reference.ReadAsync(FoodKind, default)).Deserialize<WellnessFoodCatalog>(JsonSerializerOptions.Web)!;
        var exercises = (await reference.ReadAsync(ExerciseKind, default)).Deserialize<WellnessExerciseCatalog>(JsonSerializerOptions.Web)!;
        foreach (var (code, food) in WellnessNutrition.Catalog)
            AssertBytes(food, foods.Foods[code], $"alimento {code}");
        foreach (var (code, exercise) in WellnessExercise.ReferenceCatalog().Exercises)
            AssertBytes(exercise, exercises.Exercises[code], $"ejercicio {code}");

        foreach (var (goal, vegetarian, dairyFree) in new[]
        {
            (WellnessGoal.LoseWeight, false, false),
            (WellnessGoal.GainMuscle, true, false),
            (WellnessGoal.Tone, true, true),
        })
        {
            var original = new WellnessProfile(WellnessSex.Female, 40, 168, 82, 90,
                goal == WellnessGoal.GainMuscle ? 86 : 72, 1, goal, 10, 154)
            {
                Vegetarian = vegetarian,
                LactoseFree = dairyFree,
                Logs = new Dictionary<int, WellnessDailyLog> { [9] = new(.8, 7, 3, 5, 81, false) },
            };
            var fromDb = original with { FoodCatalog = foods, ExerciseCatalog = exercises };
            var expected = WellnessEngine.EvaluateRecordedTimeline(original, includeProjections: true);
            var actual = WellnessEngine.EvaluateRecordedTimeline(fromDb, includeProjections: true);
            Assert.Equal(365, actual.Days.Count);
            AssertBytes(expected, actual, $"trayectoria {goal}");

            foreach (var (before, after) in expected.Days.Zip(actual.Days))
            {
                var oldMenu = WellnessNutrition.BuildPublishedDay(original, before);
                var newMenu = WellnessNutrition.BuildPublishedDay(fromDb, after);
                AssertBytes(oldMenu, newMenu, $"menú {goal}, día {after.Day}");
                AssertBytes(WellnessNutrition.BuildOptions(original, before, oldMenu),
                    WellnessNutrition.BuildOptions(fromDb, after, newMenu), $"opciones {goal}, día {after.Day}");
            }
        }

        // Una ficha ausente o editada sigue resolviendo sus valores originales hasta publicar.
        await db.Set<MotorCatalogItem>().Where(x => x.Kind == FoodKind && x.Code == "apple").ExecuteDeleteAsync();
        var editor = new MotorCatalogEditor(store, new Motor365Store(db), TimeProvider.System);
        var walk = WellnessExercise.ReferenceCatalog().Exercises["walk"];
        await editor.UpdateAsync(ExerciseKind, "walk", new(1, new(Exercise: new(
            walk with { Definition = walk.Definition with { How = "Técnica editorial" } },
            null, WellnessExercise.UnlockWeek("walk"), null, null))), default);
        var partialFoods = (await reference.ReadAsync(FoodKind, default)).Deserialize<WellnessFoodCatalog>(JsonSerializerOptions.Web)!;
        var partialExercise = (await reference.ReadAsync(ExerciseKind, default)).Deserialize<WellnessExerciseCatalog>(JsonSerializerOptions.Web)!;
        AssertBytes(WellnessNutrition.Catalog["apple"], partialFoods.Foods["apple"], "alimento de respaldo");
        AssertBytes(walk, partialExercise.Exercises["walk"], "ejercicio de respaldo");
    }

    private static void AssertBytes<T>(T expected, T actual, string label) =>
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(expected, JsonSerializerOptions.Web).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(actual, JsonSerializerOptions.Web)), label);
}
