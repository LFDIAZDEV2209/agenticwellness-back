using System.Text.Json;
using CoppAddresd.Application.Features.Analytics;
using CoppAddresd.Domain.Entities.Analytics;
using NSubstitute;

namespace CoppAddresd.UnitTests.Analytics;

public sealed class PilotAnalyticsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 18, 0, 0, TimeSpan.Zero);
    private static readonly Guid User = Guid.NewGuid();

    [Theory]
    [InlineData("email", "paciente@example.test")]
    [InlineData("nombre", "Ada Ejemplo")]
    [InlineData("telefono", "+573000000000")]
    [InlineData("documento", "CC-1020304050")]
    [InlineData("direccion", "Calle Ejemplo 10")]
    public async Task PiiRechazaTodoElLoteInclusoDentroDeUnaDimensionPermitida(string field, string value)
    {
        var store = Substitute.For<IPilotAnalyticsStore>();
        var handler = CreateHandler(store);
        var unknown = Event("paso_completado", new Dictionary<string, string>
            { ["paso"] = "vitals", [field] = value });
        var inAllowedField = Event("paso_completado", new { paso = value });
        var inEnvelope = JsonSerializer.SerializeToElement(new Dictionary<string, object>
            { ["events"] = new[] { Event("registro_iniciado") }, [field] = value });

        foreach (var body in new[] { Batch(Event("registro_iniciado"), unknown), Batch(inAllowedField), inEnvelope })
            Assert.Equal(PilotAnalyticsIngestionResult.InvalidBatch, await handler.Handle(new(User, body), default));

        Assert.Empty(store.ReceivedCalls());
    }

    [Fact]
    public async Task ElSeudonimoEsEstablePorUsuarioYNoSePersisteLaIdentidadDelJwt()
    {
        var store = Substitute.For<IPilotAnalyticsStore>();
        var handler = CreateHandler(store);
        var body = Batch(Event("medicion_registrada", new { tipo = "weight", origen = "manual" }));
        var seen = new List<PilotAnalyticsEvent>();
        store.When(x => x.AppendAsync(Arg.Any<IReadOnlyList<PilotAnalyticsEvent>>(), Arg.Any<CancellationToken>()))
            .Do(call => seen.Add(Assert.Single(call.Arg<IReadOnlyList<PilotAnalyticsEvent>>())));
        using var cancellation = new CancellationTokenSource();

        foreach (var user in new[] { User, User, Guid.NewGuid() })
            Assert.Equal(PilotAnalyticsIngestionResult.Accepted, await handler.Handle(new(user, body), cancellation.Token));

        Assert.Matches("^[a-f0-9]{64}$", seen[0].Subject);
        Assert.Equal(seen[0], seen[1]);
        Assert.NotEqual(seen[0].Subject, seen[2].Subject);
        Assert.DoesNotContain(User.ToString(), JsonSerializer.Serialize(seen));
        Assert.Equal("weight", seen[0].MeasurementType);
        Assert.Equal("manual", seen[0].Source);
        Assert.Equal(DateTimeKind.Utc, seen[0].OccurredAt.Kind);
        await store.Received(3).AppendAsync(Arg.Any<IReadOnlyList<PilotAnalyticsEvent>>(), cancellation.Token);
    }

    [Fact]
    public async Task ClaveAusenteOInvalidaFallaSinPersistir()
    {
        var store = Substitute.For<IPilotAnalyticsStore>();
        foreach (var key in new[] { null, "invalid", Convert.ToBase64String(new byte[16]) })
        {
            var handler = new RecordPilotAnalyticsBatchHandler(store, new() { PseudonymKey = key }, new Clock());
            Assert.Equal(PilotAnalyticsIngestionResult.Unavailable,
                await handler.Handle(new(User, Batch(Event("registro_iniciado"))), default));
        }

        Assert.Empty(store.ReceivedCalls());
    }

    [Fact]
    public void RechazaLotesYEventosFueraDelContrato()
    {
        using var duplicate = JsonDocument.Parse("""{"events":[],"events":[]}""");
        Assert.Null(PilotAnalyticsBatch.Parse(duplicate.RootElement, "subject", Now));
        var bodies = new[]
        {
            Batch(),
            Batch(Enumerable.Repeat(Event("registro_iniciado"), 51).ToArray()),
            Batch(Event("evento_desconocido")),
            Batch(Event("ia_consulta")),
            Batch(Event("medicion_registrada", new { tipo = "weight", origen = "manual", valor = 70 })),
            Batch(Event("sos_activado", new { location = "0,0" })),
            Batch(Event("registro_iniciado", timestamp: "2026-11-30T18:06:00Z")),
            Batch(Event("registro_iniciado", timestamp: "2026-11-30T18:00:00")),
            Batch(Event("registro_iniciado", id: Guid.Empty)),
        };
        Assert.All(bodies, body => Assert.Null(PilotAnalyticsBatch.Parse(body, "subject", Now)));
        Assert.Equal(50, PilotAnalyticsBatch.Parse(
            Batch(Enumerable.Repeat(Event("registro_iniciado"), 50).ToArray()), "subject", Now)!.Count);
    }

    [Fact]
    public async Task ResumenUsaVentanaUtcYDevuelveTasasNulasSinDenominador()
    {
        var store = Substitute.For<IPilotAnalyticsStore>();
        var from = new DateTime(2026, 11, 24, 0, 0, 0, DateTimeKind.Utc);
        var until = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        store.SummarizeAsync(from, until, default).Returns(new PilotAnalyticsCounts(3, 2, 0, 0));
        var handler = new GetPilotAnalyticsSummaryHandler(store, new Clock());
        Assert.Null(await handler.Handle(new(31), default));
        Assert.Empty(store.ReceivedCalls());

        var summary = Assert.IsType<PilotAnalyticsSummary>(await handler.Handle(new(7), default));
        Assert.Equal(0.6667m, summary.ActivationRate);
        Assert.Null(summary.AdherenceRate);
        Assert.Equal(new DateOnly(2026, 11, 24), summary.From);
        Assert.Equal(new DateOnly(2026, 11, 30), summary.To);
        await store.Received(1).SummarizeAsync(from, until, default);
    }

    private static RecordPilotAnalyticsBatchHandler CreateHandler(IPilotAnalyticsStore store) =>
        new(store, new() { PseudonymKey = Convert.ToBase64String(new byte[32]) }, new Clock());

    private static JsonElement Batch(params JsonElement[] events) => JsonSerializer.SerializeToElement(new { events });

    private static JsonElement Event(string name, object? properties = null, string? timestamp = null, Guid? id = null)
    {
        var fields = new Dictionary<string, object>
        {
            ["eventId"] = id ?? Guid.NewGuid(),
            ["name"] = name,
            ["occurredAt"] = timestamp ?? "2026-11-29T17:00:00.1234567Z",
        };

        if (properties is not null)
            fields["properties"] = properties;

        return JsonSerializer.SerializeToElement(fields);
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
