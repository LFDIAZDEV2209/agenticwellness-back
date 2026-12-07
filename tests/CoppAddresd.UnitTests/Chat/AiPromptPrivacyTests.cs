using CoppAddresd.Infrastructure.Services;

namespace CoppAddresd.UnitTests.Chat;

/// <summary>
/// AWA-158: la redacción quita identificadores sin alterar el texto clínico que el
/// modelo necesita (series de mediciones, fechas, montos, dosis y medicamentos).
/// </summary>
public sealed class AiPromptPrivacyTests
{
    [Theory]
    [InlineData("Mi peso esta semana: 70.5 71.2 70.8")]
    [InlineData("Glucosas en ayunas: 98 105 110 120")]
    [InlineData("Pasos: 8000 9500 10200")]
    [InlineData("La cita fue el 12.05.2026 y la siguiente el 05 12 2026")]
    [InlineData("El tratamiento cuesta 12.500.000 pesos")]
    [InlineData("Presión 120/80, frecuencia 72 lpm a las 07:30")]
    [InlineData("Tomo metformina 850 mg cada 12 horas desde 2024-03-01")]
    [InlineData("Glucosa en ayunas de 120 mg/dL y HbA1c 6.8%")]
    [InlineData("El medicamento que tomo se llama Metformina.")]
    [InlineData("Necesito el documento: examen de sangre")]
    [InlineData("Llevo 1000 1200 1500 calorías los últimos tres días")]
    public void Redact_ConservaTextoClinico(string text)
    {
        Assert.Equal(text, AiPromptPrivacy.Redact(text));
    }

    [Fact]
    public void Redact_NombrePresentado_ConservaElSintoma()
    {
        var redacted = AiPromptPrivacy.Redact("me llamo Juan y tengo dolor de cabeza desde ayer.");

        Assert.Equal("me llamo [NOMBRE] y tengo dolor de cabeza desde ayer.", redacted);
    }

    [Theory]
    [InlineData("Mi nombre es Lucía Pérez Gómez, tengo 54 años", "Lucía Pérez Gómez")]
    [InlineData("My name is John Smith and I have a headache", "John Smith")]
    [InlineData("Nombre: Ana María de la Cruz; edad 40", "Ana María de la Cruz")]
    [InlineData("celular: 300 123 4567", "300 123 4567")]
    [InlineData("mi teléfono es 6011234567", "6011234567")]
    [InlineData("escríbeme al 3001234567 cuando puedas", "3001234567")]
    [InlineData("llámame al (601) 555 1234", "(601) 555 1234")]
    [InlineData("WhatsApp +57 305 392 4819", "+57 305 392 4819")]
    [InlineData("phone: 415-555-0134", "415-555-0134")]
    [InlineData("cédula 1.020.304.050", "1.020.304.050")]
    [InlineData("Mi cédula es 1.020.304.050", "1.020.304.050")]
    [InlineData("my passport is AB123456", "AB123456")]
    [InlineData("documento no. 84123917", "84123917")]
    [InlineData("documento: CC-84123917", "CC-84123917")]
    [InlineData("correo lucia.perez@example.invalid", "lucia.perez@example.invalid")]
    [InlineData("correo demo＠example．invalid", "demo＠example．invalid")]
    [InlineData("dirección: Calle 72 # 10-15, Bogotá", "Calle 72 # 10-15")]
    public void Redact_QuitaIdentificadores(string text, string identifier)
    {
        Assert.DoesNotContain(identifier, AiPromptPrivacy.Redact(text));
    }

    [Theory]
    [InlineData("Teléfono: 2345678  120  110  95 mg/dL", "Teléfono: [TELÉFONO]  120  110  95 mg/dL")]
    [InlineData("Llama al +57 305 392 4819  120  110 mg/dL", "Llama al [TELÉFONO]  120  110 mg/dL")]
    [InlineData("Teléfono: (212) 555-0199. HbA1c 6.8%", "Teléfono: [TELÉFONO]. HbA1c 6.8%")]
    [InlineData("Dirección: Calle 72 # 10-15. Tengo dolor desde ayer.",
        "[DIRECCIÓN]. Tengo dolor desde ayer.")]
    [InlineData("Dirección: Cra. 7 No. 45-10 HbA1c: 6.8%", "[DIRECCIÓN] HbA1c: 6.8%")]
    [InlineData("Dirección: Av. Boyacá 23-45\tTSH 2.15", "[DIRECCIÓN]\tTSH 2.15")]
    public void Redact_IdentificadorSeguidoDeDatosClinicos_ConservaElSiguienteCampo(
        string text, string expected)
    {
        Assert.Equal(expected, AiPromptPrivacy.Redact(text));
    }

    [Fact]
    public void Redact_TextoLargoSinCorreo_ConservaLaEntrada()
    {
        var text = new string('a', 200_000);

        Assert.Equal(text, AiPromptPrivacy.Redact(text));
    }

    [Fact]
    public void Redact_EncabezadoConVariasEtiquetas_NoConsumeLaSiguiente()
    {
        var redacted = AiPromptPrivacy.Redact(
            "Nombre: María López Ruiz Identificación: 1020304050 Edad: 45 años");

        Assert.Equal("Nombre: [NOMBRE] Identificación: [ID] Edad: 45 años", redacted);
    }

    [Fact]
    public void RedactKnownIdentifiers_SoloQuitaLosIdsConocidos()
    {
        const string userId = "3f3f0f0f-1111-2222-3333-444444444444";
        var text = $"Llama al 601 123 4567 para tu cita el 12.05.2026. Ref {userId}";

        var redacted = AiPromptPrivacy.RedactKnownIdentifiers(text, userId);

        Assert.Equal("Llama al 601 123 4567 para tu cita el 12.05.2026. Ref [ID]", redacted);
    }
}
