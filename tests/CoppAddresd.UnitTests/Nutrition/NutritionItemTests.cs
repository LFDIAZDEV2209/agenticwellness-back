using System.Text.Json;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Application.DTOs.ProgramProgress;
using CoppAddresd.Application.Features.ProgramProgress.Commands.LogNutrition;
using CoppAddresd.Application.Features.ProgramProgress.DTOs.Nutrition;
using CoppAddresd.Domain.Entities.ProgramProgress;
using CoppAddresd.Domain.Enums.ProgramProgress;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.UnitTests.Nutrition;

public sealed class NutritionItemTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly NutritionIntakeItem Food = new("Pan integral", "1 rebanada", 78, 3, 12, 2);
    private static readonly NutritionIntakePayload Meal = new(78, 3, 12, 2, null, null, null, null, [Food]);

    [Fact]
    public void PostAndPutShareOptionalIntakeAndSnapshotPreservesOrder()
    {
        const string body = """
            {"mealCode":1,"intake":{"items":[{"name":"Pan integral","portion":"1 rebanada",
              "calories":78,"proteinG":3,"carbsG":12,"fatG":2},{"name":"Manzana","portion":"100 g"}]}}
            """;
        var post = JsonSerializer.Deserialize<LogNutritionRequest>(body, Web)!;
        var put = JsonSerializer.Deserialize<UpdateNutritionIntakeRequest>(body, Web)!;
        Assert.Equal(Food, post.Intake!.Items![0]);
        Assert.Equal(post.Intake.Items, put.Intake!.Items);
        Assert.Null(JsonSerializer.Deserialize<LogNutritionRequest>("""{"mealCode":1,"intake":{"calories":78}}""", Web)!.Intake!.Items);
        var dto = new NutritionIntakeLogDto("des", default, 78, 3, 12, 2, null, null, "manual", null, default);
        Assert.False(JsonSerializer.SerializeToElement(dto, Web).TryGetProperty("items", out _));
        var json = JsonSerializer.SerializeToElement(dto with { Items = put.Intake.Items }, Web);
        Assert.Equal("Manzana", json.GetProperty("items")[1].GetProperty("name").GetString());
        Assert.Equal(3, json.GetProperty("items")[0].GetProperty("proteinG").GetInt32());
    }

    [Fact]
    public void JsonbRoundTripAndEditsAreTrackedWithoutConnecting()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql().Options);
        var field = db.Model.FindEntityType(typeof(NutritionIntakeLog))!.FindProperty("Items")!;
        Assert.Equal("jsonb", field.GetColumnType());
        Assert.True(field.IsNullable);
        var converter = field.GetTypeMapping().Converter!;
        var json = Assert.IsType<string>(converter.ConvertToProvider(Meal.Items));
        var items = Assert.IsType<NutritionIntakeItem[]>(converter.ConvertFromProvider(json));
        Assert.Equal(Meal.Items, items);
        Assert.Null(converter.ConvertFromProvider(null));
        var row = new NutritionIntakeLog { Id = Guid.NewGuid(), Items = items };
        db.Attach(row);
        items[0] = Food with { Portion = "2 rebanadas" };
        Assert.True(db.Entry(row).Property(x => x.Items).IsModified);
        row.Items = null;
        Assert.True(db.Entry(row).Property(x => x.Items).IsModified);
    }

    [Fact]
    public void BothValidatorsRejectInvalidItemsAndWater()
    {
        var user = Guid.NewGuid();
        void Check(MealCode code, NutritionIntakeItem[]? items, bool valid)
        {
            var intake = Meal with { Items = items };
            Assert.Equal(valid, new LogNutritionCommandValidator().Validate(new LogNutritionCommand(user, code, Intake: intake)).IsValid);
            Assert.Equal(valid, new UpdateNutritionIntakeCommandValidator().Validate(new UpdateNutritionIntakeCommand(user, code, Intake: intake)).IsValid);
        }
        Check(MealCode.des, null, true);
        Check(MealCode.des, [], true);
        Check(MealCode.alm, [Food], true);
        Check(MealCode.agua, [Food], false);
        Check(MealCode.cen, [null!], false);
        Check(MealCode.cen, [Food with { Name = " " }], false);
        Check(MealCode.cen, [Food with { Portion = "x\ny" }], false);
        Check(MealCode.cen, [Food with { ProteinG = -1 }], false);
        Check(MealCode.cen, Enumerable.Repeat(Food, 51).ToArray(), false);
    }

    [Fact]
    public void RetriesIncludePortionsEvenWhenMealTotalsAreIdentical()
    {
        string Hash(NutritionIntakeItem[]? items) =>
            NutritionIntakeRequestFingerprint.Create(MealCode.des, null, Meal with { Items = items });
        Assert.Equal(Hash(null), Hash([]));
        Assert.Equal(Hash([Food]), Hash([Food with { Calories = 78.0m }]));
        Assert.NotEqual(Hash([Food]), Hash([Food with { Portion = "50 g" }]));
        Assert.NotEqual(Hash([Food]), Hash([Food with { Name = "Otro pan" }]));
    }
}
