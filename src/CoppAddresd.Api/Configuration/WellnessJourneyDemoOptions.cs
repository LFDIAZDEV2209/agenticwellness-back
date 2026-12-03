namespace CoppAddresd.Api.Configuration;

public sealed record WellnessJourneyDemoOptions(bool Enabled, bool FailureOnFirstAttempt, TimeSpan Delay)
{
    public static WellnessJourneyDemoOptions From(IConfiguration configuration, IHostEnvironment environment)
    {
        // El flag es el único interruptor. Antes se exigía Development/Staging, pero el
        // entorno desplegado se declara Production incluso en la fase de pruebas: eso
        // apagaba el flujo para los testers aunque la configuración estuviera activa.
        // Sigue apagado por defecto: sin "WellnessJourneyDemo:Enabled=true" no corre nada.
        _ = environment;
        var enabled = configuration.GetValue<bool>("WellnessJourneyDemo:Enabled");
        return new(
            enabled,
            enabled && configuration.GetValue<bool>("WellnessJourneyDemo:FailureOnFirstAttempt"),
            TimeSpan.FromSeconds(enabled ? Math.Clamp(configuration.GetValue("WellnessJourneyDemo:DelaySeconds", 2), 1, 8) : 0));
    }
}
