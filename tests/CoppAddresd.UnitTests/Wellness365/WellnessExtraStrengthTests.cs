using System.Text.Json;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Domain.Wellness365;

namespace CoppAddresd.UnitTests.Wellness365;

// AWA-252: los ejercicios de fuerza nuevos solo entran si un catálogo publicado los incluye.
public sealed class WellnessExtraStrengthTests
{
    private static readonly WellnessProfile Profile =
        new(WellnessSex.Female, 40, 168, 82, 90, 72, 1, WellnessGoal.GainMuscle, 1, 154);

    [Fact]
    public void Sin_borradores_publicados_la_rotacion_no_cambia()
    {
        var published = Profile with { ExerciseCatalog = WellnessExercise.ReferenceCatalog() };

        Assert.All(Enumerable.Range(1, WellnessEngine.PlanLength), day => Assert.Equal(
            WellnessExercise.ForDay(Profile, day).Items.Select(item => item.Id),
            WellnessExercise.ForDay(published, day).Items.Select(item => item.Id)));
    }

    [Fact]
    public void Con_los_borradores_publicados_hay_mas_variedad_desde_su_semana()
    {
        var catalog = WithDrafts();
        var extra = catalog.Exercises.Values.Where(entry => entry.Pool is not null).ToArray();
        var extended = Profile with { ExerciseCatalog = catalog };

        Assert.Equal(9, extra.Length);
        var year = Enumerable.Range(1, WellnessEngine.PlanLength)
            .SelectMany(day => WellnessExercise.ForDay(extended, day).Items.Select(item => (Day: day, item.Id)))
            .ToArray();
        Assert.All(extra, entry => Assert.Contains(year, item => item.Id == entry.Definition.Id));
        Assert.All(extra, entry => Assert.DoesNotContain(year,
            item => item.Id == entry.Definition.Id && (item.Day + 6) / 7 < entry.UnlockWeek));

        int Distinct(WellnessProfile profile) => Enumerable.Range(22 * 7 + 1, 28)
            .SelectMany(day => WellnessExercise.ForDay(profile, day).Items)
            .Where(item => item.Definition.Category == "Fuerza").Select(item => item.Id).Distinct().Count();
        Assert.True(Distinct(extended) > Distinct(Profile));

        var day = year.First(item => item.Id == extra[0].Definition.Id).Day;
        Assert.NotEmpty(MotorProjection.ExerciseSession(WellnessEngine.EvaluateRecordedTimeline(extended, default,
            includeProjections: true).Days[day - 1], catalog)!.Items);
        Assert.NotEmpty(WellnessExercise.ForDay(extended, day, swapForPain: true).Items);
    }

    [Theory]
    [InlineData("\"pool\": \"push\"", "\"pool\": \"cardio\"")]
    [InlineData("\"unlockWeek\": 3", "\"unlockWeek\": 60")]
    [InlineData("\"cat\": \"Fuerza\"", "\"cat\": \"Cardio\"")]
    public void Un_borrador_fuera_de_las_reglas_no_se_publica(string valid, string invalid)
    {
        var drafts = Drafts();
        var at = drafts.IndexOf(valid, StringComparison.Ordinal);
        var broken = drafts[..at] + invalid + drafts[(at + valid.Length)..];

        var error = Assert.Throws<MotorException>(() => Apply(broken));
        Assert.Equal("invalid_parameters", error.Code);
    }

    private static WellnessExerciseCatalog WithDrafts() =>
        JsonSerializer.Deserialize<WellnessExerciseCatalog>(Apply(Drafts()), JsonSerializerOptions.Web)!;

    private static string Apply(string patch) => MotorContentBundles.Apply(MotorContentBundles.Exercise,
        MotorContentBundles.Baseline(MotorContentBundles.Exercise), JsonSerializer.Deserialize<JsonElement>(patch));

    private static string Drafts()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "CoppAddresd.slnx"))) folder = folder.Parent!;
        return File.ReadAllText(Path.Combine(folder.FullName, "docs/modules/motor-365/ejercicios-fuerza-borrador.json"));
    }
}
