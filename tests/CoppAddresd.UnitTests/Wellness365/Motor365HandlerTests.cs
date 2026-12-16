using System.Text.Json;
using System.Security.Claims;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Application.Features.Wellness365;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Wellness365;
using FluentValidation.TestHelper;

using NSubstitute;

namespace CoppAddresd.UnitTests.Wellness365;

public sealed class Motor365HandlerTests
{
    private readonly Guid id = Guid.NewGuid();
    private readonly Guid user = Guid.NewGuid();
    private readonly IMotor365Store store = Substitute.For<IMotor365Store>();
    private readonly IMotor365Actor actor = Substitute.For<IMotor365Actor>();
    private readonly IPatientScopeGuard scope = Substitute.For<IPatientScopeGuard>();
    private readonly TimeProvider clock = new TestClock();

    [Fact]
    public async Task Alta_encola_plan_y_respeta_el_dia_local()
    {
        SetUp();
        Transactions<MotorPersonWrite>(true);
        store.LoadAsync(id, true, Arg.Any<CancellationToken>()).Returns(new MotorData(null, null, false, null, []));
        var receipts = Receipts();
        store.FindCurrentReceiptsAsync(id, user, false, "1.0", Arg.Any<CancellationToken>()).Returns(receipts);
        var queue = Substitute.For<IMotor365SnapshotQueue>();
        var handler = new WriteMotorPersonHandler(new(store, actor, scope, clock, queue));
        using var cancellation = new CancellationTokenSource();
        var result = await handler.Handle(new(null, Input()), cancellation.Token);
        Assert.True(result.Created);
        Assert.True(result.Result.Status.Ok);
        Assert.Equal(id, result.Result.Id);
        store.Received(1).AddPerson(Arg.Is<Motor365Person>(p => p.StartDate == new DateOnly(2026, 11, 25)));
        queue.Received(1).TryEnqueue(id);
    }

    [Fact]
    public async Task Plan_diario_devuelve_cuatro_comidas_y_respeta_la_pausa()
    {
        SetUp();
        PlanRead<(Motor365Person, MotorData, MotorPersonDto, Motor365EngineParams?, MotorServingCatalogs?, IReadOnlyList<Motor365EngineEvent>?)>();
        var log = new Motor365DailyLog { Day = 1, Adherence = .8m, SleepHours = 8, Energy = 5, Pain = 8 };
        var data = Existing() with { Logs = [log] };
        data.Person!.StartDate = data.Person.StartDate.AddDays(-1);
        store.LoadAsync(id, true, Arg.Any<CancellationToken>()).Returns(data);
        var handler = new GetMotorDayHandler(new(store, actor, scope, clock));
        var result = await handler.Handle(new(id, 2), default);
        Assert.True(result.Pause);
        Assert.False(result.Train);
        Assert.Empty(result.Exercise.Items);
        Assert.Equal(4, result.Menu!.Count);
        Assert.All(result.Menu, meal => Assert.NotEmpty(meal.Items));
    }

    // AWA-249: la semana o el mes que se comparten salen de los días siguientes a hoy.
    [Fact]
    public async Task Los_dias_siguientes_traen_fecha_menu_y_no_pasan_del_final_del_plan()
    {
        SetUp();
        PlanRead<(Motor365Person, MotorData, MotorPersonDto, Motor365EngineParams?, MotorServingCatalogs?, IReadOnlyList<Motor365EngineEvent>?)>();
        var data = Existing();
        store.LoadAsync(id, true, Arg.Any<CancellationToken>()).Returns(data);
        var motor = new MotorPeople(store, actor, scope, clock);

        var week = await motor.ReadUpcomingDaysAsync(id, 6, default);

        Assert.Equal(6, week.Days.Count);
        Assert.Equal(Enumerable.Range(week.Today + 1, 6), week.Days.Select(day => day.Day));
        Assert.Equal(week.TodayLocalDate.AddDays(1), week.Days[0].Date);
        Assert.All(week.Days, day => Assert.Equal(4, day.MealPlan!.Meals.Count));

        data.Person!.StartDate = data.Person.StartDate.AddDays(-(WellnessEngine.PlanLength - 3));
        data.Person.CalendarAnchorDate = null; // la primera lectura fijó el ancla del calendario
        data.Person.CalendarAnchorDay = null;
        var end = await motor.ReadUpcomingDaysAsync(id, 30, default);
        Assert.Equal(WellnessEngine.PlanLength, end.Days[^1].Day);
        Assert.Equal(WellnessEngine.PlanLength - end.Today, end.Days.Count);
    }

    [Fact]
    public async Task Solo_el_plan_actual_propio_incluye_el_objetivo_persistido()
    {
        SetUp();
        PlanRead<(Motor365Person, MotorData, MotorPersonDto, Motor365EngineParams?, MotorServingCatalogs?, IReadOnlyList<Motor365EngineEvent>?)>();
        var data = Existing();
        data.Person!.Goal = WellnessGoal.GainMuscle;
        data.Person.TargetWeightKg = 79.5m;
        store.LoadAsync(id, true, Arg.Any<CancellationToken>()).Returns(data);
        var patient = Substitute.For<IPatientScopeActor>();
        patient.UserId.Returns(user);
        var motor = new MotorPeople(store, actor, scope, clock);
        var controller = new Motor365PlanController(scope, patient, motor, Substitute.For<IWellnessPlanGate>(),
            new MotorWeightProgressReader(motor, Substitute.For<IMetricsHistoryRepository>()))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("aud", "app")], "test"))
            } }
        };
        async Task<JsonElement> Read(string person, string? day)
        {
            var result = await controller.Get(person, day, default);
            var body = Assert.IsType<Motor365DayResponse>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
            return JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web);
        }

        var objective = (await Read("me", null)).GetProperty("objective");
        Assert.Equal(3, objective.EnumerateObject().Count());
        Assert.Equal("masa", objective.GetProperty("goal").GetString());
        Assert.Equal(75m, objective.GetProperty("initialWeightKg").GetDecimal());
        Assert.Equal(79.5m, objective.GetProperty("targetWeightKg").GetDecimal());
        Assert.False((await Read("me", "1")).TryGetProperty("objective", out _));
        Assert.False((await Read(id.ToString(), null)).TryGetProperty("objective", out _));
        Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
            await controller.Get(Guid.NewGuid().ToString(), null, default)).StatusCode);
    }

    [Fact]
    public async Task Consentimiento_revocado_y_paciente_ajeno_no_entregan_plan()
    {
        SetUp();
        PlanRead<(Motor365Person, MotorData, int, Motor365EngineParams?, Motor365PlanSnapshot?, DateTimeOffset, MotorServingCatalogs?)>();
        store.LoadAsync(id, true, Arg.Any<CancellationToken>()).Returns(Existing() with { Receipts = null });
        var handler = new GetMotorPlanHandler(new(store, actor, scope, clock));
        var locked = await Assert.ThrowsAsync<MotorException>(() => handler.Handle(new(id), default));
        Assert.Equal("plan_locked", locked.Code);
        Assert.Equal("terms", locked.Status!.Code);
        var foreign = Guid.NewGuid();
        var hidden = await Assert.ThrowsAsync<MotorException>(() => handler.Handle(new(foreign), default));
        Assert.Equal("person_not_found", hidden.Code);
        await store.DidNotReceive().LoadAsync(foreign, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cierre_futuro_rechazado_y_repeticion_idempotente()
    {
        SetUp();
        Transactions<MotorLogResult>(true);
        var log = new Motor365DailyLog { Day = 1, Adherence = .8m, SleepHours = 8, Energy = 5, Pain = 0 };
        store.LoadAsync(id, true, Arg.Any<CancellationToken>()).Returns(Existing() with { Logs = [log] });
        var handler = new PutMotorLogHandler(new(store, actor, scope, clock));
        var input = new MotorLogInput(.8m, 8, 5, 0, [], null, null, null);
        var future = await Assert.ThrowsAsync<MotorException>(() => handler.Handle(new(id, 2, input), default));
        Assert.Equal("future_day", future.Code);
        var replay = await handler.Handle(new(id, 1, input), default);
        Assert.Equal(1, replay.Ver);
        store.DidNotReceive().AddAudit(Arg.Any<Motor365AuditLog>());
    }

    [Fact]
    public async Task Parametros_se_versionan_y_el_motor_aplica_el_piso_publicado()
    {
        SetUp();
        Transactions<MotorParamsDto>(true);
        var handler = new PutMotorParamsHandler(store, actor, clock);
        var request = new PutMotorParams(new(JsonSerializer.SerializeToElement(new { floorF = 2000 }), "Prueba", 1));
        var result = await handler.Handle(request, default);
        Assert.Equal(2, result.ParamsVersion);
        Assert.Equal(1200, result.Defaults.FloorFemale);
        var profile = new WellnessProfile(WellnessSex.Female, 40, 165, 70, 85, 65, 1, WellnessGoal.LoseWeight, 1, 1)
            { Parameters = result.Params };
        Assert.Equal(2000, WellnessEngine.Simulate(profile).Days[0].Targets.Kcal);
        store.Received(1).AddParams(Arg.Is<Motor365EngineParams>(p => p.Version == 2 && p.ChangedBy == user));
        var invalid = request with { Input = request.Input with { Params = JsonSerializer.SerializeToElement(new { step = -1 }) } };
        Assert.Equal("invalid_parameters", (await Assert.ThrowsAsync<MotorException>(() => handler.Handle(invalid, default))).Code);
    }

    [Fact]
    public void Validadores_rechazan_rangos_y_aceptan_borradores_del_cuestionario()
    {
        var upsert = new WriteMotorPersonValidator();
        upsert.TestValidate(new WriteMotorPerson(null, Input() with { ParqA = new short?[7] })).ShouldNotHaveAnyValidationErrors();
        upsert.TestValidate(new WriteMotorPerson(null, Input() with { ParqA = [2], Act = 5 })).ShouldHaveValidationErrorFor("Input.ParqA");
        var log = new PutMotorLogValidator();
        log.TestValidate(new PutMotorLog(id, 0, new(null, 25, 6, 11, ["other"], null, null, 2))).ShouldHaveValidationErrorFor(x => x.Day);
        log.TestValidate(new PutMotorLog(id, 1, new(.75m, 7, 4, 0, ["fatiga"], 75, null, 1))).ShouldNotHaveAnyValidationErrors();
    }

    private void SetUp()
    {
        actor.UserId.Returns(user);
        actor.IsApp.Returns(true);
        scope.EnsureSelfAsync(user, Arg.Any<CancellationToken>()).Returns(id);
        store.FindSubjectAsync(id, Arg.Any<CancellationToken>()).Returns(new MotorSubject(id, user, "Prueba", "America/Bogota"));
    }

    private void Transactions<T>(bool write) =>
        store.InTransactionAsync(write, Arg.Any<Func<CancellationToken, Task<T>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<T>>>()(call.Arg<CancellationToken>()));

    private void PlanRead<T>() =>
        store.InPlanReadAsync(Arg.Any<Func<CancellationToken, Task<T>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<T>>>()(call.Arg<CancellationToken>()));

    private static MotorPersonInput Input() => new(null, Guid.NewGuid(), null, "F", 35, 165, 75, 90, 70, 2, "bajar",
        "m", 0, 0, [0, 0, 0, 0, 0, 0, 0], [0, 0, 0, 0, 0, 0], null, null, new(null, "1.0"), null, null, null);

    private MotorReceipts Receipts() => new(new(Guid.NewGuid(), "1.0", clock.GetUtcNow()), new(Guid.NewGuid(), "1.0", clock.GetUtcNow()));

    private MotorData Existing() => new(new Motor365Person { PatientId = id, BirthYear = 1991, ActivityLevel = 2, HeightCm = 165,
        InitialWeightKg = 75, InitialWaistCm = 90, StartDate = new DateOnly(2026, 11, 25) }, new()
        {
            PersonId = id, SubmissionId = Guid.NewGuid(),
            ParQ1 = 0, ParQ2 = 0, ParQ3 = 0, ParQ4 = 0, ParQ5 = 0, ParQ6 = 0, ParQ7 = 0,
            Nqs1 = 0, Nqs2 = 0, Nqs3 = 0, Nqs4 = 0, Nqs5 = 0, Nqs6 = 0,
        }, false, Receipts(), []);
    private sealed class TestClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 26, 2, 0, 0, TimeSpan.Zero);
    }
}
