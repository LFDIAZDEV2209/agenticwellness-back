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
        Assert.Equal(100m, meal.Calories);
        Assert.Equal(5m, meal.ProteinG);
        await Assert.ThrowsAsync<ValidationException>(() => service.EstimateAsync(Guid.NewGuid(), "des",
            new([new("pan", 50), new("unknown", 10)]), default));
        await Assert.ThrowsAsync<ValidationException>(() => service.EstimateAsync(Guid.NewGuid(), "des",
            new([new("pan", 50)], [1], "image/png"), default));
    }
}
