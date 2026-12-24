using CoppAddresd.Domain.Entities;

namespace CoppAddresd.Application.Interfaces;

/// <summary>Persistencia de los reportes que las personas hacen sobre respuestas de Vita.</summary>
public interface IChatReportRepository
{
    /// <summary>Cuántos reportes hizo la persona desde <paramref name="since"/> (límite por hora).</summary>
    Task<int> CountSinceAsync(Guid userId, DateTimeOffset since, CancellationToken ct = default);

    /// <summary>El reporte existente de esta persona para la misma respuesta y motivo, o null.</summary>
    Task<ChatMessageReport?> FindDuplicateAsync(Guid userId, string executionId, string reason, CancellationToken ct = default);

    /// <summary>
    /// Guarda el reporte. Devuelve el reporte existente si otro envío idéntico
    /// ganó la carrera por el índice único, o el nuevo.
    /// </summary>
    Task<ChatMessageReport> AddAsync(ChatMessageReport report, CancellationToken ct = default);
}
