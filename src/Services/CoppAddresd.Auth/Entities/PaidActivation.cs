namespace CoppAddresd.Auth.Entities;

public sealed class PaidActivation
{
    public const string DeletedState = "deleted";
    public const string SimulatedProvider = "simulated";

    /// <summary>Origen del cobro: simulado, Whop o Whop en sandbox.</summary>
    public string Provider { get; set; } = SimulatedProvider;
    /// <summary>Último cobro que sostiene la vigencia.</summary>
    public string? ProviderPaymentId { get; set; }
    public string? ProviderMembershipId { get; set; }
    public string? ProviderRefundedPaymentId { get; set; }
    /// <summary>Marca de la membresía en el proveedor, para descartar lecturas antiguas.</summary>
    public DateTime? ProviderUpdatedAt { get; set; }
    public DateTime? ProviderSyncedAt { get; set; }
    /// <summary>Fin del periodo pagado. <see cref="MembershipExpiresAt"/> puede incluir la gracia.</summary>
    public DateTime? CurrentPeriodEnd { get; set; }
    public DateTime? LastRenewedAt { get; set; }
    public bool IsSimulated => Provider == SimulatedProvider;

    public string MembershipState { get; set; } = "active";
    public DateTime? MembershipExpiresAt { get; set; }
    public bool MembershipPaid { get; set; } = true;
    public int MembershipRevision { get; set; }
    public byte[]? CheckoutKeyHash { get; set; }
    public byte[]? ActivationCodeHash { get; set; }
    public DateTime? ActivationCodeExpiresAt { get; set; }

    public Guid PaymentId { get; set; }
    public string SupportReference { get; set; } = null!;
    public string? MemberName { get; set; }
    public string Email { get; set; } = null!;
    public string Plan { get; set; } = null!;
    public int AmountCents { get; set; }
    public string Language { get; set; } = null!;
    public DateTime ConfirmedAt { get; set; }
    public DateTime? TrialStartedAt { get; set; }
    public DateTime LastEmailRequestedAt { get; set; }
    public DateTime? NextEmailAttemptAt { get; set; }
    public DateTime? EmailLeaseUntil { get; set; }
    public int EmailRevision { get; set; }
    public int EmailAttempts { get; set; }
    public DateTime? RedeemedAt { get; set; }
    public Guid? LinkedUserId { get; set; }
    public ApplicationUser? LinkedUser { get; set; }
    public Guid? SetupSessionId { get; set; }
    public DateTime? SetupSessionExpiresAt { get; set; }

    public void RecordRedemption(DateTime now, Guid? sessionId, DateTime? sessionExpiresAt)
    {
        RedeemedAt = now;
        SetupSessionId = sessionId;
        SetupSessionExpiresAt = sessionExpiresAt;
        NextEmailAttemptAt = null;
        EmailLeaseUntil = null;
    }
}


public sealed class PaidMembershipDemoEvent
{
    public Guid PaymentId { get; set; }
    public Guid EventId { get; set; }
    public int Revision { get; set; }
    public string Kind { get; set; } = null!;
    public int AmountCents { get; set; }
    public DateTime OccurredAt { get; set; }
}

public sealed class PaidActivationEmailAttempt
{
    public Guid PaymentId { get; set; }
    public int EmailRevision { get; set; }
    public int Attempt { get; set; }
    public string Outcome { get; set; } = null!;
    public DateTime OccurredAt { get; set; }
}
