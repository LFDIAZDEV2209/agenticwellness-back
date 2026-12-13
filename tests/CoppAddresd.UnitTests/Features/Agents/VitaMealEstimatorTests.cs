using CoppAddresd.Application.DTOs.FoodAi;
using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.FoodAi;
using CoppAddresd.Application.Interfaces;
using FluentValidation;
using MediatR;
using NSubstitute;

namespace CoppAddresd.UnitTests.Features.Agents;

public sealed class VitaMealEstimatorTests
{
    [Fact]
    public async Task OnlyKnownFoodsWithPortionsAreEstimated()
    {
        var provider = Substitute.For<INutritionProvider>();
        provider.GetNutritionAsync("pan", default).Returns(new FoodNutritionDto("pan", 100, 200, 10, 30, 4, 5, 0, 0, "test", "1"));
        var service = new VitaMealEstimator(provider, new NutritionCalculator(), Substitute.For<ISender>());
        var meal = await service.EstimateAsync(Guid.NewGuid(), "des", new([new("pan", 50)]), default);
        var item = Assert.Single(meal.ToIntake("vita_chat").Items!);
        Assert.Equal("pan", item.Name);
        Assert.Equal("50 g", item.Portion);
        Assert.Equal(100m, item.Calories);
        Assert.Equal(100m, meal.Calories);
        Assert.Equal(5m, meal.ProteinG);
        await Assert.ThrowsAsync<ValidationException>(() => service.EstimateAsync(Guid.NewGuid(), "des",
            new([new("pan", 50), new("unknown", 10)]), default));
        await Assert.ThrowsAsync<ValidationException>(() => service.EstimateAsync(Guid.NewGuid(), "des",
            new([new("pan", 50)], [1], "image/png"), default));
    }

    [Theory]
    [InlineData("manzana")]
    [InlineData("Apple")]
    public async Task ExactMotorNamesFillMissingVisionAliasesWithoutGuessingVarietyOrFiber(string apple)
    {
        var service = new VitaMealEstimator(Substitute.For<INutritionProvider>(),
            new NutritionCalculator(), Substitute.For<ISender>());
        var meal = await service.EstimateAsync(Guid.NewGuid(), "des",
            new([new(apple, 100), new("Pan integral", 50)]), default);
        Assert.Equal(177m, meal.Calories);
        Assert.Equal(5.3m, meal.ProteinG);
        Assert.Null(meal.FiberG);
        Assert.Equal(52m, meal.Items![0].Calories);
        Assert.Equal(125m, meal.Items[1].Calories);
        await Assert.ThrowsAsync<ValidationException>(() => service.EstimateAsync(Guid.NewGuid(), "des",
            new([new(apple, 100), new("pan", 50)]), default));
    }

    [Fact]
    public async Task TransientPhotoPreservesEstimatedPortionsAndMacros()
    {
        var sender = Substitute.For<ISender>();
        var food = new DetectedFoodDto("Manzana", 0.9, new(1, 2, 3, 4),
            Portion: new("unidad", 120, 80, 160, 0.9, "ref"),
            NutritionResult: new(new(60, 1, 14, 0, 2, null, null), null, "ok"));
        sender.Send(Arg.Any<AnalyzeFoodImageCommand>(), Arg.Any<CancellationToken>())
            .Returns(new AnalyzeFoodImageResult("id", "ok", "1", "1", "1", 20, [food],
                Intake: new(60, 1, 14, 0, 2)));
        var service = new VitaMealEstimator(Substitute.For<INutritionProvider>(), new NutritionCalculator(), sender);
        var meal = await service.EstimateAsync(Guid.NewGuid(), "mer",
            new(Photo: [1], ContentType: "image/jpeg"), default);
        var item = Assert.Single(meal.ToIntake("vita_chat").Items!);
        Assert.Equal("Manzana", item.Name);
        Assert.Equal("120 g", item.Portion);
        Assert.Equal(14, item.CarbsG);
    }

    [Fact]
    public void TwelveFoodsSurviveEncryptedConfirmation()
    {
        var tokens = CoppAddresd.Api.Security.VitaProposalTokens.ForCapture(
            Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        var items = Enumerable.Range(1, 12).Select(i =>
            new CoppAddresd.Domain.Entities.ProgramProgress.NutritionIntakeItem(
                $"{i} {new string('á', 95)}", "50 g", 100, 5, 15, 2)).ToArray();
        var now = DateTimeOffset.UtcNow;
        var capture = new VitaCaptureProposal(Guid.NewGuid(), Guid.NewGuid(), "vita_chat", "turn",
            new("record_meal", null, null, null, now, null, null, null, null,
                new(Guid.NewGuid(), new(2026, 12, 12), new("des", 1200, Items: items), null), Estimated: true),
            now.AddMinutes(5), Guid.NewGuid());
        var token = tokens.Protect(capture);
        Assert.InRange(token.Length, 4097, VitaCaptureRules.MaxTokenLength);
        Assert.Equal(items, tokens.Unprotect(token).Data.Program!.Meal!.Items);
    }
}
