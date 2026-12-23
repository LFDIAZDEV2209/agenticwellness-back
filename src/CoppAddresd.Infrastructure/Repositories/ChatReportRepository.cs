using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CoppAddresd.Infrastructure.Repositories;

public sealed class ChatReportRepository(AppDbContext db) : IChatReportRepository
{
    public Task<int> CountSinceAsync(Guid userId, DateTimeOffset since, CancellationToken ct = default) =>
        db.ChatMessageReports.AsNoTracking().CountAsync(r => r.UserId == userId && r.CreatedAt >= since, ct);

    public Task<ChatMessageReport?> FindDuplicateAsync(
        Guid userId, string executionId, string reason, CancellationToken ct = default) =>
        db.ChatMessageReports.AsNoTracking().FirstOrDefaultAsync(
            r => r.UserId == userId && r.ExecutionId == executionId && r.Reason == reason, ct);

    public async Task<ChatMessageReport> AddAsync(ChatMessageReport report, CancellationToken ct = default)
    {
        db.ChatMessageReports.Add(report);
        try
        {
            await db.SaveChangesAsync(ct);
            return report;
        }
        catch (DbUpdateException ex) when (
            report.ExecutionId is not null
            && ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Dos envíos idénticos casi a la vez: gana uno y el otro recibe el mismo reporte.
            db.Entry(report).State = EntityState.Detached;
            var existing = await FindDuplicateAsync(report.UserId, report.ExecutionId, report.Reason, ct);
            if (existing is null) throw;
            return existing;
        }
    }
}
