using System.Text.Json;
using CoppAddresd.Application.Features.Medications;
using FluentValidation;
using NSubstitute;

namespace CoppAddresd.UnitTests.Medications;

// AWA-246: varios síntomas por reporte, los propios y el resumen del mes.
public sealed class MedicationSymptomReportTests
{
    private static readonly TimeZoneInfo Bogota = TimeZoneInfo.FindSystemTimeZoneById("America/Bogota");
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
    private readonly IMedicationMonitoringStore store = Substitute.For<IMedicationMonitoringStore>();

    [Fact]
    public async Task A_report_keeps_every_symptom_and_the_joined_text_for_older_readers()
    {
        await Report(new(Guid.NewGuid(), null, "", "moderate", Symptoms: [" Náuseas ", "Sed de noche", "náuseas"]));

        await store.Received(1).ReportEffectAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), "patient_reported",
            Arg.Is<MedicationEffectRequest>(r => r.Symptom == "Náuseas, Sed de noche"
                && r.Symptoms!.SequenceEqual(new[] { "Náuseas", "Sed de noche" })),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_single_symptom_report_is_unchanged()
    {
        await Report(new(Guid.NewGuid(), null, " Mareo ", "mild"));

        await store.Received(1).ReportEffectAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), "patient_reported",
            Arg.Is<MedicationEffectRequest>(r => r.Symptom == "Mareo" && r.Symptoms == null), Arg.Any<CancellationToken>());
        // El hash de idempotencia sale del JSON: sin la lista, es el mismo de antes.
        Assert.DoesNotContain("Symptoms", JsonSerializer.Serialize(new MedicationEffectRequest(Guid.Empty, null, "Mareo", "mild")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    public async Task The_list_takes_between_one_and_ten_symptoms(int count) =>
        await Assert.ThrowsAsync<ValidationException>(() => Report(
            new(Guid.NewGuid(), null, "x", "mild", Symptoms: [.. Enumerable.Range(1, count).Select(i => $"s{i}")])));

    [Fact]
    public async Task A_blank_or_too_long_name_is_rejected()
    {
        await Assert.ThrowsAsync<ValidationException>(() => Report(new(Guid.NewGuid(), null, "", "mild", Symptoms: ["Mareo", " "])));
        await Assert.ThrowsAsync<ValidationException>(() => Report(new(Guid.NewGuid(), null, "", "mild", Symptoms: [new string('a', 101)])));
    }

    [Fact]
    public void Insights_count_each_symptom_and_summarise_the_month()
    {
        var insights = MedicationEffectInsights.Build(
        [
            Effect(1, "severe", "Náuseas", "Mareo"),
            Effect(3, "mild", "Mareo"),
            Effect(3, "mild", "Sed de noche"),
            Effect(35, "moderate", "Fatiga"),   // 10 de noviembre: mes anterior, antes del día 15
        ], Now, Bogota);

        Assert.Equal("Mareo", insights.TopSymptoms[0].Symptom);
        Assert.Equal(2, insights.TopSymptoms[0].Count);
        Assert.Equal(new DateOnly(2026, 12, 1), insights.Month.From);
        Assert.Equal((3, 2, 1, 1), (insights.Month.Reports, insights.Month.Days, insights.Month.Severe, insights.Month.PreviousReports));
        Assert.Equal("Mareo", insights.Month.TopSymptoms[0]);
        Assert.Equal(new[] { "Náuseas", "Mareo", "Sed de noche", "Fatiga" }, insights.KnownSymptoms);
    }

    [Fact]
    public void The_previous_month_is_compared_up_to_the_same_day()
    {
        var insights = MedicationEffectInsights.Build(
        [
            Effect(30, "mild", "Mareo"),   // 15 de noviembre: mismo día, cuenta
            Effect(29, "mild", "Mareo"),   // 16 de noviembre: después de "a esta altura"
            Effect(17, "mild", "Mareo"),   // 28 de noviembre: tampoco
        ], Now, Bogota);

        Assert.Equal(1, insights.Month.PreviousReports);
    }

    [Fact]
    public void An_empty_month_reads_as_zero()
    {
        var insights = MedicationEffectInsights.Build([], Now, Bogota);
        Assert.Equal((0, 0, 0, 0), (insights.Month.Reports, insights.Month.Days, insights.Month.Severe, insights.Month.PreviousReports));
        Assert.Empty(insights.Month.TopSymptoms);
        Assert.Empty(insights.KnownSymptoms);
    }

    private Task Report(MedicationEffectRequest request) =>
        new MedicationMonitoringService(store, TimeProvider.System)
            .ReportAsync(Guid.NewGuid(), Guid.NewGuid(), "patient_reported", request, default);

    private static MedicationEffectDto Effect(int daysAgo, string severity, params string[] symptoms)
    {
        var at = Now.UtcDateTime.AddDays(-daysAgo);
        return new(Guid.NewGuid(), Guid.NewGuid(), null, null, string.Join(", ", symptoms), severity, "open", null, at, at, 1, [], symptoms);
    }
}
