using System.Text.Json;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Data;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Auth.Services;

/// <summary>Guarda una sola vez los avisos que interesan, sin conservar su contenido.</summary>
public sealed class WhopWebhookInbox(AuthDbContext db, WhopSettings settings)
{
    public async Task StoreAsync(string webhookId, JsonElement envelope, CancellationToken ct)
    {
        if (Text(envelope, "account_id") != settings.AccountId
            || Text(envelope, "type") is not { Length: <= 64 } type
            || !envelope.TryGetProperty("data", out var data)
            || ResourceId(type, data) is not { Length: > 0 and <= 64 } resourceId)
            return;

        var now = DateTime.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO auth."PaymentWebhookEvents"
                ("WebhookId", "Type", "ResourceId", "ReceivedAt", "NextAttemptAt", "Attempts")
            VALUES ({webhookId}, {type}, {resourceId}, {now}, {now}, 0)
            ON CONFLICT ("WebhookId") DO NOTHING
            """, ct);
    }

    /// <summary>Pago o membresía que hay que releer. <c>null</c> para eventos que no se atienden.</summary>
    internal static string? ResourceId(string type, JsonElement data) => type switch
    {
        "payment.succeeded" or "payment.failed" or "payment.requires_action"
            or "membership.activated" or "membership.updated" => Text(data, "id"),
        "refund.created" or "refund.updated" or "dispute.created" => Text(data, "payment_id")
            ?? (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("payment", out var payment)
                ? Text(payment, "id") : null),
        _ => null,
    };

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
