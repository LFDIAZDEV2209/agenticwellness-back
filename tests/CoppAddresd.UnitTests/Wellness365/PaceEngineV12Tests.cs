using System.Text.Json;
using CoppAddresd.Domain.Wellness365;

namespace CoppAddresd.UnitTests.Wellness365;

// AWA-255: el port debe dar lo mismo que ritmo-engine.js con las correcciones de AWA-254.
// La referencia (Fixtures/ritmo-v12.json) se generó con ese JavaScript.
public sealed class PaceEngineV12Tests
{
    private static readonly JsonElement Fixture = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Wellness365", "Fixtures", "ritmo-v12.json"))).RootElement;
    private static readonly DateOnly Today = new(2026, 12, 16);

    [Fact]
    public void Nutricion_ejercicio_y_dias_coinciden_con_el_original()
    {
        foreach (var item in Cases())
        {
            var person = Person(item);
            Same(item, "elegibilidad", PaceEngineV12.Eligibility(person));
            foreach (var expected in item.GetProperty("ritmos").EnumerateArray())
            {
                var pace = expected.GetProperty("ritmo").GetString()!;
                Same(expected, "nutricion", PaceEngineV12.Nutrition(person, pace));
                Same(expected, "nutricionRampa", PaceEngineV12.Nutrition(person, pace,
                    new(PreviousPace: "suave", WeekInPace: 1, PreviousWeekMinutes: 120)));
                Same(expected, "nutricionPausa", PaceEngineV12.Nutrition(person, pace, new(DietBreak: true)));
                Same(expected, "nutricionMantenimiento", PaceEngineV12.Nutrition(person, pace, new(Maintenance: true)));
                Same(expected, "ejercicio", PaceEngineV12.Exercise(person, pace, 100, "amarillo"));
                Same(expected, "ejercicioRojo", PaceEngineV12.Exercise(person, pace, trafficLight: "rojo"));
                Same(expected, "dias", PaceEngineV12.Projection(person, pace, Today));
                Same(expected, "diasReales", PaceEngineV12.Projection(person, pace, Today, 0.8));
            }
        }
    }

    [Fact]
    public void Pedidos_de_cambio_y_reajuste_semanal_coinciden_con_el_original()
    {
        int requests = 0, reviews = 0;
        foreach (var item in Cases())
        {
            var person = Person(item);
            foreach (var expected in item.GetProperty("pedidos").EnumerateArray())
            {
                var state = expected.GetProperty("estado");
                Same(expected, "resultado", PaceEngineV12.RequestChange(person, new PaceState(
                    state.GetProperty("ritmo").GetString()!, Today, state.GetProperty("semanasEnRitmo").GetInt32(),
                    state.GetProperty("adherencia4s").GetDouble(), state.GetProperty("avanceEnRango").GetBoolean(),
                    state.GetProperty("semaforo").GetString(), state.GetProperty("volumenSemanaAnterior").GetDouble()),
                    expected.GetProperty("nuevo").GetString()!));
                requests++;
            }
            foreach (var expected in item.GetProperty("reajustes").EnumerateArray())
            {
                var history = expected.GetProperty("historia");
                Same(expected, "resultado", PaceEngineV12.Review(person, expected.GetProperty("ritmo").GetString()!, Today,
                    new(Doubles(history, "pesos")!, Doubles(history, "cinturas"), Optional(history, "adherencia4s"),
                        (int)(Optional(history, "diasHambreFatiga") ?? 0), (int)(Optional(history, "diasSuenoMalo") ?? 0),
                        history.TryGetProperty("perdioFuerza", out var lost) && lost.GetBoolean(),
                        (int)(Optional(history, "semaforoRojoDias") ?? 0),
                        (int)(Optional(history, "semanasEnIntensoSeguidas") ?? 0))));
                reviews++;
            }
        }
        Assert.True(requests > 100 && reviews > 100);
    }

    [Fact]
    public void Un_bloqueo_medico_frena_el_ritmo_activo()
    {
        var person = new PacePerson("perder", 95, 162, 34, "F", 2,
            Flags: new(PregnancyOrLactation: true, FitnessTestPassed: true));

        var review = PaceEngineV12.Review(person, PaceEngineV12.Intense, Today, new([95]));

        Assert.Equal(PaceEngineV12.Gentle, review.NewPace);
        Assert.True(review.Maintenance);
        Assert.True(review.NotifyProfessional);
        Assert.Equal(0, PaceEngineV12.Nutrition(person, review.NewPace, new(Maintenance: true)).DeficitKcal);
    }

    [Fact]
    public void Una_aprobacion_vieja_no_sube_dos_niveles()
    {
        var person = new PacePerson("perder", 95, 162, 34, "F", 2, Flags: new(FitnessTestPassed: true));

        Assert.True(PaceEngineV12.RequestStillApplies(person, "moderado", "moderado", "intenso"));
        Assert.False(PaceEngineV12.RequestStillApplies(person, "suave", "moderado", "intenso"));
        Assert.False(PaceEngineV12.RequestStillApplies(
            person with { Flags = new(PregnancyOrLactation: true) }, "moderado", "moderado", "intenso"));
    }

    [Theory]
    [InlineData("2026-12-21", false, "2026-12-22", "2026-12-21")]
    [InlineData("2026-12-21", true, "2026-12-28", "2026-12-28")]
    [InlineData("2026-12-20", false, "2026-12-21", "2026-12-21")]
    [InlineData("2026-12-20", true, "2026-12-21", "2026-12-21")]
    public void La_semana_se_guarda_por_su_lunes(string today, bool rising, string effective, string monday)
    {
        var date = PaceEngineV12.EffectiveDate(DateOnly.Parse(today), rising);

        Assert.Equal(DateOnly.Parse(effective), date);
        Assert.Equal(DateOnly.Parse(monday), PaceEngineV12.WeekKey(date));
    }

    private static IEnumerable<JsonElement> Cases() => Fixture.GetProperty("casos").EnumerateArray();

    private static double? Optional(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.GetDouble() : null;

    private static double[]? Doubles(JsonElement element, string name) => element.TryGetProperty(name, out var value)
        ? value.EnumerateArray().Select(x => x.GetDouble()).ToArray() : null;

    private static PacePerson Person(JsonElement item)
    {
        var p = item.GetProperty("persona");
        var f = p.GetProperty("banderas");
        bool Flag(string name) => f.TryGetProperty(name, out var value) && value.GetBoolean();
        return new(p.GetProperty("objetivo").GetString()!, p.GetProperty("peso").GetDouble(),
            p.GetProperty("talla").GetDouble(), p.GetProperty("edad").GetInt32(), p.GetProperty("sexo").GetString()!,
            p.TryGetProperty("nivel", out var level) ? level.GetInt32() : null,
            Optional(p, "factorActividad"), Optional(p, "metaKg"),
            new(Flag("menorEdad"), Flag("embarazoLactancia"), Flag("insulinaOHipoglucemiantes"), Flag("antecedenteTCA"),
                Flag("reglaRoja"), Flag("avalMedico"), Flag("testAptitudOk")));
    }

    private static void Same<T>(JsonElement owner, string name, T actual) => Compare(owner.GetProperty(name),
        JsonSerializer.SerializeToElement(actual, JsonSerializerOptions.Web), name);

    private static void Compare(JsonElement expected, JsonElement actual, string path)
    {
        Assert.True(expected.ValueKind == actual.ValueKind, $"{path}: {expected.GetRawText()} != {actual.GetRawText()}");
        switch (expected.ValueKind)
        {
            case JsonValueKind.Object:
                var names = expected.EnumerateObject().Select(x => x.Name).Order().ToArray();
                Assert.True(names.SequenceEqual(actual.EnumerateObject().Select(x => x.Name).Order()), $"{path}: campos");
                foreach (var property in expected.EnumerateObject())
                    Compare(property.Value, actual.GetProperty(property.Name), path + "." + property.Name);
                break;
            case JsonValueKind.Array:
                Assert.True(expected.GetArrayLength() == actual.GetArrayLength(), $"{path}: {expected.GetRawText()} != {actual.GetRawText()}");
                for (var i = 0; i < expected.GetArrayLength(); i++) Compare(expected[i], actual[i], $"{path}[{i}]");
                break;
            case JsonValueKind.Number:
                Assert.True(Math.Abs(expected.GetDouble() - actual.GetDouble()) < 1e-9,
                    $"{path}: {expected.GetRawText()} != {actual.GetRawText()}");
                break;
            case JsonValueKind.String:
                Assert.True(expected.GetString() == actual.GetString(), $"{path}: {expected.GetString()} != {actual.GetString()}");
                break;
        }
    }
}
