using CoppAddresd.Api.Controllers;
using Xunit;

namespace CoppAddresd.UnitTests.Wellness365;

public sealed class WellnessJourneyGoalValidationTests
{
    [Theory]
    [InlineData("bajar")]
    [InlineData("masa")]
    [InlineData("def")]
    public void AcceptsTheSupportedGoals(string goal) =>
        Assert.Null(WellnessJourneyDemoController.Validate(ValidDraft(goal)));

    [Theory]
    [InlineData(null)]
    [InlineData("unknown")]
    public void RejectsMissingAndUnknownGoals(string? goal)
    {
        var issue = WellnessJourneyDemoController.Validate(ValidDraft(goal));
        Assert.NotNull(issue);
        Assert.Equal("unsupported_goal", issue.Code);
        Assert.Equal("goal", issue.Field);
    }

    [Theory]
    [InlineData("bajar")]
    [InlineData("def")]
    public void KeepsTheLowBmiGateForDeficitGoals(string goal)
    {
        var issue = WellnessJourneyDemoController.Validate(ValidDraft(goal) with { WeightKg = 50 });
        Assert.NotNull(issue);
        Assert.Equal("bmi", issue.Code);
        Assert.Equal("goal", issue.Field);
    }

    [Fact]
    public void AllowsMuscleGainAtLowBmiInLineWithTheQuestionnaire() =>
        Assert.Null(WellnessJourneyDemoController.Validate(ValidDraft("masa") with { WeightKg = 50 }));

    [Theory]
    [InlineData("masa")]
    [InlineData("def")]
    public void NewGoalsStillRequireExerciseClearanceWhenIndicated(string goal)
    {
        var draft = ValidDraft(goal) with { Parq = [1, 0, 0, 0, 0, 0, 0] };
        Assert.Equal("doctorConfirmed", WellnessJourneyDemoController.Validate(draft)?.Field);
    }

    private static WellnessJourneyDemoController.JourneyDraft ValidDraft(string? goal) =>
        new(
            Goal: goal, Sex: "F", Age: 30, HeightCm: 170, WeightKg: 70, WaistCm: 76,
            TargetWeightKg: goal == "masa" ? 75 : 65, Activity: 2, Pace: "m",
            Vegetarian: false, DairyFree: false, Parq: [0, 0, 0, 0, 0, 0, 0],
            Nqs: [0, 0, 0, 0, 0, 0], DoctorConfirmed: false, NutritionistConfirmed: false,
            Terms: new("wellness-v1-2026-11", DateTimeOffset.UnixEpoch));
}
