using CoppAddresd.Application.Features.Wellness365;

namespace CoppAddresd.Application.Features.Chat;

/// <summary>Only registered for a voice agent that permits first_message overrides.</summary>
public sealed class VitaGreeting(IProtocolRewards rewards, TimeProvider clock)
{
    public async Task<string?> ReadAsync(Guid patient, string timezone, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMilliseconds(200));
        try
        {
            var snapshot = await rewards.ReadAsync(patient, budget.Token);
            var local = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), TimeZoneInfo.FindSystemTimeZoneById(timezone));
            return Render(local, snapshot.Today);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null; // Keep the provider's default greeting on an unavailable snapshot.
        }
    }

    public static string? Render(DateTimeOffset local, ProtocolRewardDay today)
    {
        if (today.LocalDate != DateOnly.FromDateTime(local.DateTime)) return null;
        var hello = local.Hour switch
        {
            >= 5 and < 12 => "Buenos días",
            >= 12 and < 19 => "Buenas tardes",
            _ => "Buenas noches"
        };
        var topic = today switch
        {
            { Closed: true } => "Ya cerraste el día. ¿Cómo te fue?",
            _ when !today.Steps.ContainsKey("emotional") => "¿Cómo te sientes hoy?",
            _ when !today.Steps.ContainsKey("diet") => "¿Repasamos el menú de hoy?",
            _ when !today.Steps.ContainsKey("exercise") => "¿Miramos qué actividad tienes hoy?",
            _ when !today.Steps.ContainsKey("vitals") => "¿Quieres revisar tus mediciones?",
            _ => "¿Repasamos tu día antes de cerrarlo?"
        };
        return $"{hello}, soy Vita. {topic}";
    }
}
