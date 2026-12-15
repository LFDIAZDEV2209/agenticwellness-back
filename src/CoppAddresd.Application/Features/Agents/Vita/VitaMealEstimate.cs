using CoppAddresd.Domain.Wellness365;
using CoppAddresd.Domain.Entities.ProgramProgress;
using CoppAddresd.Application.DTOs.FoodAi;
using CoppAddresd.Application.Features.FoodAi;
using CoppAddresd.Application.Interfaces;
using MediatR;

namespace CoppAddresd.Application.Features.Agents.Vita;

/// <summary>Alimento relatado por el paciente.</summary>
/// <param name="Name">Nombre con las palabras del paciente. Es lo que ve en la tarjeta.</param>
/// <param name="Grams">Gramos dichos por el paciente o estimados por Vita.</param>
/// <param name="Estimated">Indica que Vita estimó los gramos a partir de una porción normal.</param>
/// <param name="Key">Identificador del diccionario nutricional. Sin él se busca por nombre.</param>
public sealed record VitaMealItem(string Name, int Grams, bool Estimated = false, string? Key = null);
public sealed record VitaMealEstimate(VitaMealItem[]? Foods = null, byte[]? Photo = null, string? ContentType = null);

public sealed class VitaMealEstimator(INutritionProvider foods, INutritionCalculator calculator, ISender sender)
{
    private static NutritionIntakeItem Item(string name, string portion, NutritionValueDto value) =>
        new(name, portion, value.Calories, value.Protein, value.Carbohydrates, value.Fat);

    public async Task<VitaMealCapture> EstimateAsync(Guid userId, string code, VitaMealEstimate estimate, CancellationToken ct)
    {
        if (code is not ("des" or "alm" or "mer" or "cen"))
            throw VitaCaptureRules.Invalid("mealCode", "VITA_CAPTURE_INVALID_MEAL");
        if (estimate is { Photo: { Length: > 0 and <= 10000000 } photo, Foods: null })
        {
            var file = estimate.ContentType switch
            {
                "image/jpeg" => "meal.jpg", "image/png" => "meal.png", "image/webp" => "meal.webp",
                _ => throw VitaCaptureRules.Invalid("photo", "VITA_CAPTURE_INVALID_PHOTO")
            };
            using var stream = new MemoryStream(photo, writable: false);
            var analysis = await sender.Send(new AnalyzeFoodImageCommand(stream, file,
                estimate.ContentType!, photo.Length, userId) { Transient = true }, ct);
            if (analysis.Intake is not { } intake || analysis.Foods.Count == 0
                || analysis.Foods.Any(f => f.NutritionResult?.Nutrition is null))
                throw VitaCaptureRules.Invalid("photo", "VITA_CAPTURE_UNKNOWN_FOOD");
            return new(code, intake.Calories, intake.ProteinG, intake.CarbsG, intake.FatG, intake.FiberG,
                Items: analysis.Foods.Select(f => Item(f.Name,
                    f.Portion?.EstimatedGrams is > 0 and var grams ? $"≈ {grams} g" :
                    !string.IsNullOrWhiteSpace(f.Portion?.PortionSize) ? f.Portion.PortionSize :
                    throw VitaCaptureRules.Invalid("photo", "VITA_CAPTURE_INVALID_PORTION"),
                    f.NutritionResult!.Nutrition!) with { Estimated = true }).ToArray());
        }
        if (estimate is not { Foods: { Length: > 0 and <= 12 } items, Photo: null, ContentType: null })
            throw VitaCaptureRules.Invalid("foods", "VITA_CAPTURE_INVALID_MEAL");
        var values = new List<NutritionValueDto>();
        var fiberKnown = true;
        for (var position = 0; position < items.Length; position++)
        {
            var item = items[position];
            // La posición permite preguntar solo por el alimento que falta, sin devolver su nombre.
            var field = $"foods[{position}]";
            if (item is not { Grams: >= 1 and <= 5000, Name.Length: >= 1 and <= 100 }
                || string.IsNullOrWhiteSpace(item.Name) || item.Name.Any(char.IsControl)
                || item.Key is { } key && (key.Length is 0 or > 100 || key.Any(char.IsControl)))
                throw VitaCaptureRules.Invalid(field, "VITA_CAPTURE_INVALID_PORTION");
            var lookup = (item.Key ?? item.Name).Trim();
            var entry = await foods.GetNutritionAsync(lookup, ct);
            if (entry is null)
            {
                // The vision dictionary may lack the localized name used in the Motor menu.
                var matches = WellnessNutrition.Catalog.Values.Where(f =>
                    lookup.Equals(f.Es, StringComparison.OrdinalIgnoreCase) ||
                    lookup.Equals(f.En, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (matches is not [var food])
                    throw VitaCaptureRules.Invalid(field, "VITA_CAPTURE_UNKNOWN_FOOD");
                fiberKnown &= food.FiberG.HasValue;
                entry = new FoodNutritionDto(lookup, 100, (decimal)food.Kcal, (decimal)food.Protein,
                    (decimal)food.Carbs, (decimal)food.Fat, (decimal)(food.FiberG ?? 0),
                    0, 0, "Motor365", "food-and-templates");
            }
            if (entry.ServingGrams != 100
                || calculator.Calculate(entry, item.Grams, null, null).Nutrition is not { } nutrition)
                throw VitaCaptureRules.Invalid(field, "VITA_CAPTURE_UNKNOWN_FOOD");
            values.Add(nutrition);
        }
        return new(code, values.Sum(x => x.Calories), values.Sum(x => x.Protein),
            values.Sum(x => x.Carbohydrates), values.Sum(x => x.Fat), fiberKnown ? values.Sum(x => x.Fiber) : null,
            Items: items.Select((food, index) =>
                Item(food.Name, food.Estimated ? $"≈ {food.Grams} g" : $"{food.Grams} g", values[index])
                    with { Estimated = food.Estimated ? true : null }).ToArray());
    }
}
