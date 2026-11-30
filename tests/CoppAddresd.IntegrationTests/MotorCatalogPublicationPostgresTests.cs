using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Domain.Wellness365;
using CoppAddresd.Infrastructure.Repositories;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace CoppAddresd.IntegrationTests;

public sealed partial class MotorCatalogPostgresTests
{
    [NutritionPostgresFact]
    public async Task UnaFichaNuevaSoloEntraAlPlanTrasPublicarSuVersionFirmada()
    {
        await using var db = Context();
        var clock = TimeProvider.System;
        var store = new MotorCatalogStore(db);
        var motor = new Motor365Store(db);
        var editor = new MotorCatalogEditor(store, motor, clock);
        var actor = Substitute.For<IMotor365Actor>();
        actor.UserId.Returns(user);
        var signer = Guid.NewGuid();
        var date = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var license = new MotorReviewerLicense(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "Prueba", "KAN154", date.AddDays(-1), date.AddYears(1));
        var settings = Options.Create(new Motor365ContentReviewOptions
        {
            Enabled = true,
            Matrix = new[] { "nutrition", "exercise" }.Select(area => new MotorReviewerRule
            {
                Area = area, OrganizationId = license.OrganizationId, ProfessionalTypeId = license.ProfessionalTypeId!.Value,
                StateId = license.StateId!.Value, LicenseType = license.Type,
            }).ToList(),
        });
        var publication = new Motor365ContentPublication(
            ContentStore(new Motor365ContentStore(db), signer, license), motor, actor, clock, settings);
        var drafts = new MotorCatalogDrafts(editor, new MotorCatalogReference(store), publication);

        const string foodCode = "kan154-apple";
        const string exerciseCode = "kan154-walk";
        var food = WellnessNutrition.Catalog["apple"] with { Es = "Manzana KAN-154" };
        var walk = WellnessExercise.ReferenceCatalog().Exercises["walk"];
        var exercise = walk with { Definition = walk.Definition with { Id = exerciseCode, Name = "Caminata KAN-154" }, SlotOf = "walk" };
        var exerciseItem = new MotorCatalogExercise(exercise, "cardio", WellnessExercise.UnlockWeek("walk"), 4, null);
        await editor.CreateAsync(FoodKind, foodCode, new(Food: new(food, "apple")), default);
        await editor.CreateAsync(ExerciseKind, exerciseCode, new(Exercise: exerciseItem), default);

        var input = new MotorCatalogStage(1, 1, "Revisión de catálogo");
        await ErrorAsync("version_conflict", () => drafts.StageAsync(FoodKind, foodCode, input with { ExpectedVersion = 2 }, default));
        var foodDraft = await drafts.StageAsync(FoodKind, foodCode, input, default);
        var exerciseDraft = await drafts.StageAsync(ExerciseKind, exerciseCode, input, default);
        Assert.DoesNotContain(foodCode, (await publication.ReadPublicFoodsAsync(default)).Foods.Keys);
        Assert.DoesNotContain(exerciseCode, (await publication.ReadPublicExercisesAsync(default)).Exercises.Keys);
        await ErrorAsync("content_review_required", () => publication.PublishAsync(foodDraft.Id, default));

        await editor.UpdateAsync(FoodKind, foodCode, new(1,
            new(Food: new(food with { Es = "Edición pendiente posterior" }, "apple"))), default);
        actor.UserId.Returns(signer);
        foreach (var draft in new[] { foodDraft, exerciseDraft })
            await publication.ApproveAsync(draft.Id, new(draft.Hash, clock.GetUtcNow().AddDays(30), null), default);

        actor.UserId.Returns(user);
        foreach (var draft in new[] { foodDraft, exerciseDraft })
            Assert.Equal(2, (await publication.PublishAsync(draft.Id, default)).PublishedVersion);
        await ErrorAsync("version_conflict", () => drafts.StageAsync(FoodKind, foodCode, input with { ExpectedVersion = 2 }, default));

        var servedFoods = await publication.ReadPublicFoodsAsync(default);
        var servedExercises = await publication.ReadPublicExercisesAsync(default);
        Assert.Equal(food.Es, servedFoods.Foods[foodCode].Es);
        Assert.Equal(exerciseCode, servedExercises.ForSlot("walk").Definition.Id);

        var profile = new WellnessProfile(WellnessSex.Female, 40, 168, 82, 90, 72, 1, WellnessGoal.LoseWeight, 1, 154)
        {
            FoodCatalog = servedFoods, ExerciseCatalog = servedExercises,
        };
        var year = WellnessEngine.EvaluateRecordedTimeline(profile, includeProjections: true);
        Assert.Contains(year.Days.SelectMany(x => x.Exercise.Items), x => x.Id == exerciseCode);
        Assert.Contains(year.Days.SelectMany(day => WellnessNutrition.BuildOptions(profile, day, WellnessNutrition.BuildPublishedDay(profile, day)))
            .SelectMany(slot => slot.Options).SelectMany(option => option.Items), x => x.FoodId == foodCode);
        await ErrorAsync("catalog_referenced", () => editor.DeleteAsync(FoodKind, foodCode, 2, default));
        await ErrorAsync("catalog_referenced", () => editor.DeleteAsync(ExerciseKind, exerciseCode, 1, default));
    }

    private static IMotor365ContentStore ContentStore(Motor365ContentStore persisted, Guid signer, MotorReviewerLicense license)
    {
        var store = Substitute.For<IMotor365ContentStore>();
        store.FindAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => persisted.FindAsync(call.Arg<Guid>(), call.Arg<CancellationToken>()));
        store.PublishedContentAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => persisted.PublishedContentAsync(call.Arg<string>(), call.Arg<CancellationToken>()));
        store.VerifiedLicensesAsync(signer, Arg.Any<CancellationToken>()).Returns(new[] { license });
        store.When(x => x.Add(Arg.Any<Motor365ParameterDraft>())).Do(call => persisted.Add(call.Arg<Motor365ParameterDraft>()));
        return store;
    }
}
