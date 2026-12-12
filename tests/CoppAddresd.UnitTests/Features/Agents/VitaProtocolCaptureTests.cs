using CoppAddresd.Application.Features.Agents.Vita;
using FluentValidation;

namespace CoppAddresd.UnitTests.Features.Agents;

public sealed class VitaProtocolCaptureTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly VitaCaptureData Session = new("complete_exercise", null, null, null, Now,
        null, null, null, null, Protocol: new("exercise", new(2026, 12, 11), 40, 17));

    [Fact]
    public void MotorSessionRequiresItsDayAndDuration()
    {
        VitaCaptureRules.Validate(Session, Now);
        foreach (var invalid in new[] { Session.Protocol! with { Minutes = null }, Session.Protocol! with { Day = 0 },
            Session.Protocol! with { Day = 366 }, Session.Protocol! with { Step = "chest" } })
            Assert.Throws<ValidationException>(() => VitaCaptureRules.Validate(Session with { Protocol = invalid }, Now));
    }

    [Theory]
    [InlineData("diet", true)]
    [InlineData("vitals", true)]
    [InlineData("chest", true)]
    [InlineData("emotional", false)]
    [InlineData("exercise", false)]
    [InlineData("close", false)]
    public void NoGenericShortcutForMoodExerciseOrClosure(string step, bool allowed)
    {
        var data = Session with { Tool = "complete_protocol_step", Protocol = new(step, new(2026, 12, 12)) };
        if (allowed) VitaCaptureRules.Validate(data, Now);
        else Assert.Throws<ValidationException>(() => VitaCaptureRules.Validate(data, Now));
    }

    [Fact]
    public void ClosingRequiresEveryAnswerAndNeverSharesAnExerciseProposal()
    {
        var input = new VitaDayInput(.9m, 7m, 4, 0, false, []);
        var closing = Session with { Tool = "close_day", Closure = input, Protocol = new("close", new(2026, 12, 12), 41) };
        VitaCaptureRules.Validate(closing, Now);
        Assert.Throws<ValidationException>(() => VitaCaptureRules.Validate(Session with { Closure = input }, Now));
        Assert.Throws<ValidationException>(() => VitaCaptureRules.Validate(closing with { Closure = null }, Now));
        foreach (var invalid in new[] { input with { Adherence = 90 }, input with { Pain = null },
            input with { SleepHours = 25 }, input with { Energy = 0 }, input with { Symptoms = null },
            input with { Symptoms = ["arbitrary"] }, input with { CompletedExercise = null } })
            Assert.Throws<ValidationException>(() => VitaCaptureRules.Validate(closing with { Closure = invalid }, Now));
    }
}
