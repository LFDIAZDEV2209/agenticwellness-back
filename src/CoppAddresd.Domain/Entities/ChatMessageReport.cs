namespace CoppAddresd.Domain.Entities;

/// <summary>
/// Reporte de una persona sobre una respuesta de Vita (el asistente de IA).
/// Existe para que el equipo pueda revisar contenido ofensivo, peligroso o
/// incorrecto generado por IA (política de contenido generado por IA de Google
/// Play). El vínculo con el usuario es por <see cref="UserId"/> (auth.Users, FK
/// por SQL con borrado en cascada, igual que <see cref="DeviceToken"/>), así
/// que el reporte se elimina con la cuenta.
/// </summary>
public sealed class ChatMessageReport
{
    public const int MaxReplyTextLength = 4000;
    public const int MaxCommentLength = 1000;
    public const int MaxExecutionIdLength = 128;

    public static readonly string[] Reasons = ["offensive", "unsafe", "inaccurate", "other"];
    public static readonly string[] Sources = ["text", "voice"];

    public Guid Id { get; set; }

    /// <summary>Id del usuario en <c>auth.Users</c> (FK por SQL). Siempre sale del JWT, nunca del cuerpo.</summary>
    public Guid UserId { get; set; }

    /// <summary>Id de ejecución de la respuesta en el ai-service, si el cliente lo conservaba en memoria.</summary>
    public string? ExecutionId { get; set; }

    /// <summary><c>offensive</c> | <c>unsafe</c> | <c>inaccurate</c> | <c>other</c>.</summary>
    public string Reason { get; set; } = default!;

    /// <summary><c>text</c> (chat) o <c>voice</c> (transcripción de la llamada).</summary>
    public string Source { get; set; } = default!;

    /// <summary>Comentario opcional de la persona.</summary>
    public string? Comment { get; set; }

    /// <summary>
    /// Texto de la respuesta tal como la persona la vio. Es lo único que el
    /// equipo necesita para revisarla; no incluye lo que la persona escribió.
    /// </summary>
    public string ReplyText { get; set; } = default!;

    /// <summary><c>open</c> | <c>reviewed</c> | <c>dismissed</c>; lo cambia el equipo, nunca la app.</summary>
    public string Status { get; set; } = "open";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
