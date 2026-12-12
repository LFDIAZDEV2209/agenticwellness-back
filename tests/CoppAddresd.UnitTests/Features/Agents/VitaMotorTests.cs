using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Features.Wellness365;

namespace CoppAddresd.UnitTests.Features.Agents;

public class VitaMotorTests
{
    [Theory]
    [InlineData("nutrition", true, false)]
    [InlineData("exercise", false, true)]
    [InlineData("day", true, true)]
    [InlineData("progress", false, false)]
    [InlineData("summary", true, false)]
    public void ScopeKeepsOnlyRequestedContent(string scope, bool food, bool week)
    {
        var date = new DateOnly(2026, 12, 12);
        var day = new MotorCalendarDay(40, 40, date, date.AddDays(-39), "UTC", "active", "open",
            null, null, 3, 1, null, new(2000, 100, 200, 60, 25, 1800))
        {
            MealPlan = new(false, false, false, new(500, 10, 30, 20),
                [new("meal", new("Cena", "Dinner"), 500,
                    [new(1, [new("rice", new("Arroz", "Rice"), 75)], new(500, 10, 30, 20))])]),
            Why = [new("Motivo", "Reason")]
        };
        var dto = VitaMotorReader.Project(day, [], null, scope);
        Assert.Equal(40, dto.Day);
        Assert.Equal(3, dto.Streak);
        Assert.Equal(week, dto.Week is not null);
        Assert.Equal(food, dto.Nutrition is not null);
        Assert.Equal(food, dto.Meals is not null);
        if (food) Assert.Contains("75", System.Text.Json.JsonSerializer.Serialize(dto.Meals));
        Assert.Equal(scope is "day" or "summary" or "exercise", dto.Why is not null);
    }
}
