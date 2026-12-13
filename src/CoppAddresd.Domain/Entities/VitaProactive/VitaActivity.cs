namespace CoppAddresd.Domain.Entities.VitaProactive;

public sealed class VitaActivity
{
    public Guid UserId { get; set; }
    public string ActivityId { get; set; } = null!;
    public string ProtectedToken { get; set; } = null!;
    public DateTime ExpiresAt { get; set; }
}
