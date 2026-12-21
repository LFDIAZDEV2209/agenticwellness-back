namespace CoppAddresd.Auth.Entities;

/// <summary>Intención de compra previa al cobro. No concede acceso.</summary>
public sealed class PaidCheckoutOrder
{
    public const string Pending = "pending";
    public const string Paid = "paid";
    public const string Review = "review";

    public Guid OrderId { get; set; }
    public string Provider { get; set; } = null!;
    public string Email { get; set; } = null!;
    public string? MemberName { get; set; }
    public string Plan { get; set; } = null!;
    public int AmountCents { get; set; }
    public string Language { get; set; } = null!;
    public byte[] CheckoutKeyHash { get; set; } = null!;
    public byte[] ActivationCodeHash { get; set; } = null!;
    public string? CheckoutConfigurationId { get; set; }
    public string? ProviderPaymentId { get; set; }
    public string Status { get; set; } = Pending;
    /// <summary>Motivo por el que un cobro requiere atención manual.</summary>
    public string? ReviewReason { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}

/// <summary>Aviso firmado del proveedor. Guarda solo identificadores, nunca el cuerpo con datos personales.</summary>
public sealed class PaymentWebhookEvent
{
    public string WebhookId { get; set; } = null!;
    public string Type { get; set; } = null!;
    public string ResourceId { get; set; } = null!;
    public DateTime ReceivedAt { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public DateTime? LeaseUntil { get; set; }
    public int Attempts { get; set; }
    public string? Outcome { get; set; }
}
