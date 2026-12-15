using System.Net.Http.Json;
using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Features.Wellness365;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace CoppAddresd.IntegrationTests;

public sealed partial class NutritionPlanWorkflowTests
{
    [NutritionPostgresFact]
    public async Task VitaPlanSettings_HostAisladoExponeMetaYRitmoSinAcciones()
    {
        await using var db = Context();
        var patient = await PatientAsync(db);
        await using var host = await VitaAHostAsync(configureServices: AddNextStepRepositories);
        using var client = VitaAClient(host);
        foreach (var scope in new[] { "plan_goal", "plan_pace" })
        {
            var url = $"{VitaARoute}/context?scope={scope}&userId={patient.UserId}";
            var result = (await client.GetFromJsonAsync<VitaContextDto>(url))!;
            Assert.Equal("ok", result.Status);
            Assert.Equal(VitaAToday, result.LocalDate);
            Assert.False(string.IsNullOrWhiteSpace(result.ResourceVersion));
            Assert.Empty(result.Actions);
            var data = result.Data!.Value;
            if (scope == "plan_goal")
                Assert.Equal("bajar", data.GetProperty("goal").GetString());
            else
            {
                Assert.Equal("m", data.GetProperty("paceToday").GetString());
                Assert.Equal("s", data.GetProperty("paceNext").GetString());
            }
        }
    }

    [NutritionPostgresFact]
    public async Task VitaPlanSettings_PostgresReadsOnlyCurrentPlanWithoutSavingCalendar()
    {
        await using var db = Context();
        var patient = await PatientAsync(db);
        var other = await PatientAsync(db);
        db.Motor365People.Add(CreateYear365Person(patient.Id, VitaAToday.AddDays(-2)));
        await db.SaveChangesAsync();
        await SeedYear365MotorConsentAsync(db, patient);

        await using var host = await VitaAHostAsync(
            medicationEnabled: false, configureServices: AddVitaPlanReadServices);
        using var client = VitaAClient(host);
        foreach (var scope in new[] { "plan_goal", "plan_pace" })
        {
            var url = $"{VitaARoute}/context?scope={scope}&userId=";
            var result = (await client.GetFromJsonAsync<VitaContextDto>(url + patient.UserId))!;
            Assert.Equal("ok", result.Status);
            Assert.Equal(VitaAToday, result.LocalDate);
            Assert.False(string.IsNullOrWhiteSpace(result.ResourceVersion));
            Assert.Empty(result.Actions);
            var data = result.Data!.Value;
            if (scope == "plan_goal")
            {
                Assert.Single(data.EnumerateObject());
                Assert.Equal("bajar", data.GetProperty("goal").GetString());
            }
            else
            {
                Assert.Equal(2, data.EnumerateObject().Count());
                Assert.Equal("m", data.GetProperty("paceToday").GetString());
                Assert.Equal("m", data.GetProperty("paceNext").GetString());
            }

            var empty = (await client.GetFromJsonAsync<VitaContextDto>(url + other.UserId))!;
            Assert.Equal("empty", empty.Status);
            Assert.Null(empty.Data);
        }

        Assert.False(await db.Motor365DailyLogs.AnyAsync());
        Assert.Null((await db.Motor365People.AsNoTracking().SingleAsync()).CalendarAnchorDate);
    }

    private static void AddVitaPlanReadServices(IServiceCollection services)
    {
        AddNextStepRepositories(services);
        services.AddSingleton<IWellnessPlanGate>(new Year365TestGate());
        services.AddSingleton(Substitute.For<IMotor365Actor>());
        services.AddSingleton(Substitute.For<IProtocolRewards>());
        services.AddScoped<MotorPeople>();
        services.AddScoped<IVitaMotorReader, VitaMotorReader>();
    }
}
