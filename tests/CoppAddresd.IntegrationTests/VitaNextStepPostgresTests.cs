using System.Net;
using System.Net.Http.Json;
using System.Diagnostics;
using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Features.Wellness365;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Application.Services.ProgramProgress;
using CoppAddresd.Domain.Enums.HealthTests;
using CoppAddresd.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace CoppAddresd.IntegrationTests;

public sealed partial class NutritionPlanWorkflowTests
{
    [NutritionPostgresFact]
    public async Task VitaNextStep_PostgresHttpReflectsCompletionAndNeverLeaksAnotherAssignment()
    {
        await using var db = Context();
        var patient = await PatientAsync(db);
        var other = await PatientAsync(db);
        var first = await BatteryAsync(db, patient.Id, completed: false);
        var foreign = await BatteryAsync(db, other.Id, completed: false);
        first.AssignedAt = VitaANow.UtcDateTime.AddDays(-1);
        foreign.AssignedAt = first.AssignedAt;
        await db.SaveChangesAsync();

        await using var host = await VitaAHostAsync(medicationEnabled: false, configureServices: AddNextStepRepositories);
        using var client = VitaAClient(host);
        var url = $"{VitaARoute}/context?scope=next_step&userId={patient.UserId}";
        var before = await client.GetFromJsonAsync<VitaContextDto>(url);
        Assert.Equal("ok", before!.Status);
        var step = before.Data!.Value.GetProperty("nextStep");
        Assert.Equal("complete_assessment", step.GetProperty("kind").GetString());
        Assert.False(step.TryGetProperty("resourceId", out _));
        Assert.Empty(before.Actions);
        Assert.False(string.IsNullOrWhiteSpace(before.ResourceVersion));

        first.Status = HealthTestAssignmentStatus.completed;
        first.CompletedAt = VitaANow.UtcDateTime;
        await db.SaveChangesAsync();

        using var versioned = await client.GetAsync(url + $"&resourceVersion={before.ResourceVersion}");
        Assert.Equal(HttpStatusCode.Conflict, versioned.StatusCode);
        var current = await client.GetFromJsonAsync<VitaContextDto>(url);
        Assert.Equal("empty", current!.Status);
        Assert.Null(current.Data);
        Assert.Empty(current.Actions);
        Assert.Equal(2, await db.HealthTestAssignments.AsNoTracking().CountAsync());
        Assert.Equal(HealthTestAssignmentStatus.pending, await db.HealthTestAssignments.AsNoTracking()
            .Where(x => x.Id == foreign.Id).Select(x => x.Status).SingleAsync());
    }

    [NutritionPostgresFact]
    public async Task VitaNextStep_Motor365CheckinUsesLivePlanWithoutWritingCalendarOrLog()
    {
        await using var db = Context();
        var patient = await PatientAsync(db);
        var person = CreateYear365Person(patient.Id, VitaAToday.AddDays(-2));
        db.Motor365People.Add(person);
        await db.SaveChangesAsync();
        await SeedYear365MotorConsentAsync(db, patient);

        await using var host = await VitaAHostAsync(medicationEnabled: false, configureServices: AddNextStepRepositories);
        using var client = VitaAClient(host);
        var url = $"{VitaARoute}/context?scope=next_step&userId={patient.UserId}";
        var before = (await client.GetFromJsonAsync<VitaContextDto>(url))!;
        Assert.Equal("ok", before.Status);
        Assert.Equal(VitaAToday, before.LocalDate);
        var step = before.Data!.Value.GetProperty("nextStep");
        Assert.Equal("complete_checkin", step.GetProperty("kind").GetString());
        Assert.Equal("pending_motor_checkin", step.GetProperty("basis").GetString());
        Assert.False(await db.Motor365DailyLogs.AnyAsync());
        Assert.Null((await db.Motor365People.AsNoTracking().SingleAsync()).CalendarAnchorDate);
        await RunLiveAiProbeAsync(client.BaseAddress!, patient.UserId!.Value);

        db.Motor365DailyLogs.Add(new()
        {
            PersonId = patient.Id, Day = 3, LogDate = VitaAToday, Adherence = .8m, SleepHours = 8, Energy = 3
        });
        await db.SaveChangesAsync();
        var after = (await client.GetFromJsonAsync<VitaContextDto>(url))!;
        Assert.Equal("empty", after.Status);
        Assert.Null(after.Data);
        Assert.Equal(1, await db.Motor365DailyLogs.CountAsync());
    }

    [NutritionPostgresFact]
    public async Task VitaContext_PostgresHttpResolvesDayAndProgressWithoutAnEnrollment()
    {
        await using var db = Context();
        var patient = await PatientAsync(db);
        await db.SaveChangesAsync();
        await using var host = await VitaAHostAsync(configureServices: AddNextStepRepositories);
        using var client = VitaAClient(host);
        foreach (var scope in new[] { "day", "progress" })
        {
            var dto = await client.GetFromJsonAsync<VitaContextDto>(
                $"{VitaARoute}/context?scope={scope}&userId={patient.UserId}");
            Assert.Equal("empty", dto!.Status);
            Assert.Empty(dto.Actions);
        }
    }

    private static void AddNextStepRepositories(IServiceCollection services)
    {
        // El host de pruebas también atiende las consultas de contexto general.
        services.AddScoped<IWellnessRepository, WellnessRepository>();
        services.AddScoped<IProgramContentResolver, ProgramContentResolver>();
        services.AddScoped<IPatientMeasurementRepository, PatientMeasurementRepository>();
        services.AddSingleton(Substitute.For<INutritionPlanWorkflow>());
        services.AddScoped<IHealthTestRepository, HealthTestRepository>();
        services.AddScoped<IMotor365Store, Motor365Store>();
        services.AddSingleton(Substitute.For<IWellnessPlanGate>());
    }

    private static async Task RunLiveAiProbeAsync(Uri url, Guid userId)
    {
        // Opcional: con ambos repos presentes, ejecuta la frontera Python contra
        // este mismo Kestrel y su PostgreSQL efímero, sin proveedor externo.
        var aiRoot = Environment.GetEnvironmentVariable("COP_VITA_AI_ROOT");
        var python = Environment.GetEnvironmentVariable("COP_VITA_AI_PYTHON");
        if (string.IsNullOrWhiteSpace(aiRoot) && string.IsNullOrWhiteSpace(python)) return;
        Assert.False(string.IsNullOrWhiteSpace(aiRoot) || string.IsNullOrWhiteSpace(python));
        var info = new ProcessStartInfo(python!)
        {
            WorkingDirectory = aiRoot!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[] { "-m", "pytest", "-q", "tests/test_vita_next_step_live.py" }) info.ArgumentList.Add(arg);
        info.Environment["COP_VITA_NEXT_STEP_URL"] = url.ToString();
        info.Environment["COP_VITA_NEXT_STEP_USER"] = userId.ToString();
        info.Environment["COP_VITA_NEXT_STEP_KEY"] = VitaAInternalKey;
        info.Environment.Remove("COP_TEST_DB_CONNECTION");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("No se inició el probe de Vita");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        Assert.True(process.ExitCode == 0, await output + "\n" + await errors);
    }

    [NutritionPostgresFact]
    public async Task VitaNextStep_WeightPresenceUsesOnlyEffectiveOwnReadingsInLocalDay()
    {
        await using var db = Context();
        var patient = await PatientAsync(db);
        var other = await PatientAsync(db);
        var (metric, unit) = await VitaAMetricAsync(db, "weight", "kg", "kg", "body_comp");
        var start = new DateTime(2026, 11, 18, 5, 0, 0, DateTimeKind.Utc);
        var now = VitaANow.UtcDateTime;
        var pending = VitaAReading(patient.Id, metric, unit, start, 81m, "patient");
        pending.Status = "pending_confirmation";
        db.ClinicalMeasurements.AddRange(pending,
            VitaAReading(patient.Id, metric, unit, start.AddSeconds(-1), 80m, "patient"),
            VitaAReading(patient.Id, metric, unit, now.AddSeconds(10), 82m, "patient"),
            VitaAReading(other.Id, metric, unit, start, 83m, "patient"));
        await db.SaveChangesAsync();

        var reader = new VitaClinicalReader(db);
        Assert.False(await reader.HasWeightAsync(patient.Id, start, now, default));
        pending.Status = "confirmed";
        await db.SaveChangesAsync();
        Assert.True(await reader.HasWeightAsync(patient.Id, start, now, default));
    }
}
