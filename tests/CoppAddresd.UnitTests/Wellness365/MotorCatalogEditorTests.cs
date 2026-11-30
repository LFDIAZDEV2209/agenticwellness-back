using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Domain.Wellness365;
using NSubstitute;

namespace CoppAddresd.UnitTests.Wellness365;

public sealed class MotorCatalogEditorTests
{
    private readonly IMotorCatalogStore items = Substitute.For<IMotorCatalogStore>();

    [Fact]
    public async Task RechazaMacrosIncoherentes()
    {
        var row = WellnessNutrition.Catalog["apple"] with { Kcal = 850, Protein = 9, Fat = 0, Carbs = 20 };
        var error = await Assert.ThrowsAsync<MotorException>(() => Editor().PreviewAsync(
            "food-catalog", "apple", new(Food: new(row)), default));
        Assert.Equal("invalid_parameters", error.Code);
    }

    [Fact]
    public async Task RechazaEjercicioSinNombreIngles()
    {
        var walk = WellnessExercise.ReferenceCatalog().Exercises["walk"];
        var exercise = walk with { Guide = walk.Guide with { En = walk.Guide.En with { Name = "" } } };
        var error = await Assert.ThrowsAsync<MotorException>(() => Editor().PreviewAsync(
            "exercise-catalog", "walk", new(Exercise: new(exercise, null, WellnessExercise.UnlockWeek("walk"), null, null)), default));
        Assert.Equal("invalid_parameters", error.Code);
    }

    [Fact]
    public async Task LaVistaPreviaAnualDetectaElCambioDeGuiaYNoGuarda()
    {
        var walk = WellnessExercise.ReferenceCatalog().Exercises["walk"];
        var exercise = walk with { Guide = walk.Guide with { En = walk.Guide.En with { Name = "Guided walk" } } };
        var impact = await Editor().PreviewAsync("exercise-catalog", "walk",
            new(Exercise: new(exercise, null, WellnessExercise.UnlockWeek("walk"), null, null)), default);

        Assert.Equal(365, impact.EvaluatedDays);
        Assert.InRange(impact.ChangedDays, 1, 365);
        Assert.InRange(impact.DaysUsingItem, 1, 365);
        Assert.InRange(impact.FirstChangedDay!.Value, 1, 365);
        items.DidNotReceive().Add(Arg.Any<MotorCatalogItem>());
    }

    private MotorCatalogEditor Editor() => new(items, Substitute.For<IMotor365Store>(), TimeProvider.System);
}
