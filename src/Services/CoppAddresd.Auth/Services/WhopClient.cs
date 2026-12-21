using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CoppAddresd.Auth.Configuration;

namespace CoppAddresd.Auth.Services;

public sealed record WhopMoney(string Amount, string Currency)
{
    /// <summary>Importe en centavos, o <c>null</c> si no es un importe exacto en USD.</summary>
    public int? UsdCents() =>
        string.Equals(Currency, "usd", StringComparison.OrdinalIgnoreCase)
        && decimal.TryParse(Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
        && value * 100 is >= 0 and <= int.MaxValue and var cents && cents == decimal.Truncate(cents)
            ? (int)cents : null;
}

public sealed record WhopPayment(
    string Id, string? AccountId, string? VariantId, string? MembershipId, string Status, string? BillingReason,
    WhopMoney? Subtotal, WhopMoney? Total, WhopMoney? RefundedAmount, DateTimeOffset? PaidAt,
    string? RecoveryUrl, Dictionary<string, JsonElement>? Metadata)
{
    public bool IsPaid => Status == "paid";

    public bool IsFullyRefunded => Total?.UsdCents() is > 0 and var total && RefundedAmount?.UsdCents() >= total;

    public Guid? OrderId => Metadata?.GetValueOrDefault(WhopClient.OrderMetadataKey) is { ValueKind: JsonValueKind.String } value
        && Guid.TryParse(value.GetString(), out var id) ? id : null;
}

public sealed record WhopMembership(
    string Id, string Status, bool CancelAtPeriodEnd, DateTimeOffset? CurrentPeriodEnd, DateTimeOffset UpdatedAt);

/// <summary>Cliente mínimo de la API de Whop. Solo servidor: usa la clave secreta de la cuenta.</summary>
public sealed class WhopClient(HttpClient http, WhopSettings settings)
{
    public const string OrderMetadataKey = "order_id";
    private const int MaxPages = 5;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Crea el checkout de una orden. <paramref name="returnUrl"/> mantiene al comprador en la web
    /// tras pagar; sin él, Whop lo lleva a su propia página de confirmación.
    /// </summary>
    public async Task<string> CreateCheckoutAsync(Guid orderId, string plan, Uri? returnUrl, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "checkout_configurations")
        {
            Content = JsonContent.Create(new
            {
                settings.AccountId,
                VariantId = settings.VariantFor(plan),
                Metadata = new Dictionary<string, string> { [OrderMetadataKey] = orderId.ToString("D") },
                RedirectUrl = returnUrl?.AbsoluteUri,
            }, options: Json),
        };
        // Reintentar la misma orden devuelve la configuración original.
        request.Headers.Add("Idempotency-Key", $"checkout-{orderId:D}");
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var created = await response.Content.ReadFromJsonAsync<Created>(Json, ct);
        return created?.Id is { Length: > 0 } id ? id
            : throw new HttpRequestException("Whop no devolvió el identificador del checkout.");
    }

    public Task<WhopPayment?> GetPaymentAsync(string id, CancellationToken ct) =>
        GetAsync<WhopPayment>($"payments/{Uri.EscapeDataString(id)}", ct);

    public Task<WhopMembership?> GetMembershipAsync(string id, CancellationToken ct) =>
        GetAsync<WhopMembership>($"memberships/{Uri.EscapeDataString(id)}", ct);

    /// <summary>Pagos cobrados desde una fecha, para recuperar avisos perdidos.</summary>
    public async Task<IReadOnlyList<WhopPayment>> ListPaidSinceAsync(DateTime since, CancellationToken ct)
    {
        var found = new List<WhopPayment>();
        string? cursor = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var url = $"payments?account_id={Uri.EscapeDataString(settings.AccountId)}&status=paid&first=50"
                + $"&created_after={Uri.EscapeDataString(since.ToString("O", CultureInfo.InvariantCulture))}"
                + (cursor is null ? "" : $"&after={Uri.EscapeDataString(cursor)}");
            var result = await GetAsync<PaymentPage>(url, ct);
            if (result is null) break;
            found.AddRange(result.Data);
            if (result.PageInfo is not { HasNextPage: true, EndCursor: { } next }) break;
            cursor = next;
        }
        return found;
    }

    private async Task<T?> GetAsync<T>(string url, CancellationToken ct) where T : class
    {
        using var response = await http.GetAsync(url, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(Json, ct);
    }

    private sealed record Created(string Id);
    private sealed record PaymentPage(IReadOnlyList<WhopPayment> Data, PageCursor? PageInfo);
    private sealed record PageCursor(bool HasNextPage, string? EndCursor);
}
