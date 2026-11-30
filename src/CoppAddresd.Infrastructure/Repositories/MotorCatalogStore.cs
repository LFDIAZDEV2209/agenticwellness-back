using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Domain.Wellness365;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Infrastructure.Repositories;

public sealed class MotorCatalogStore(AppDbContext db) : IMotorCatalogStore
{
    private DbSet<MotorCatalogItem> Items => db.Set<MotorCatalogItem>();

    public async Task<IReadOnlyList<MotorCatalogItem>> ListAsync(string kind, string? after, int limit, CancellationToken ct) =>
        await Items.AsNoTracking()
            .Where(row => row.Kind == kind && (after == null || string.Compare(row.Code, after) > 0))
            .OrderBy(row => row.Code).Take(limit).ToArrayAsync(ct);

    public Task<MotorCatalogItem?> FindAsync(string kind, string code, bool tracked, CancellationToken ct) =>
        (tracked ? Items : Items.AsNoTracking()).SingleOrDefaultAsync(row => row.Kind == kind && row.Code == code, ct);

    public async Task<IReadOnlyList<MotorCatalogItem>> ReadSeededAsync(string kind, string[] codes, CancellationToken ct) =>
        await Items.AsNoTracking().Where(row => row.Kind == kind && row.Version == 1 && codes.Contains(row.Code))
            .ToArrayAsync(ct);

    public Task<bool> IsReferencedAsync(string kind, string code, CancellationToken ct)
    {
        var section = kind == "food-catalog" ? "foods" : "exercises";
        // Los planes con catálogo publicado conservan la revisión; los borradores también retienen sus fichas.
        return db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM erp.motor365_parameter_drafts
                WHERE content_kind = {kind} AND jsonb_exists(parameters_json -> {section}, {code})
            ) AS "Value"
            """).SingleAsync(ct);
    }

    public Task<bool> MediaExistsAsync(Guid id, CancellationToken ct) => db.MediaItems.AnyAsync(x => x.Id == id, ct);

    public void Add(MotorCatalogItem row) => Items.Add(row);
    public void Remove(MotorCatalogItem row) => Items.Remove(row);
}
