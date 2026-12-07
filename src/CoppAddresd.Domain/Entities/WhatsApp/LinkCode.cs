namespace CoppAddresd.Domain.Entities.WhatsApp;

/// <summary>
/// Código de un solo uso que la app emite a la persona autenticada para vincular
/// un número de WhatsApp sin documento ni SMS (AWA-110). Solo se guarda el hash.
/// </summary>
public sealed class LinkCode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public byte[] CodeHash { get; set; } = [];
    public Guid PatientId { get; set; }
    public Guid UserId { get; set; }
    public string FirstName { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
}
