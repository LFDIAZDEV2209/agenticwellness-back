using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Domain.Wellness365;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Infrastructure.Repositories;

public sealed class Motor365ContentStore(AppDbContext db) : IMotor365ContentStore
{
    private DbSet<Motor365ParameterDraft> Drafts => db.Set<Motor365ParameterDraft>();

    public Task<Motor365ParameterDraft?> FindAsync(Guid id, CancellationToken ct) =>
        Drafts.SingleOrDefaultAsync(x => x.Id == id, ct);

    public async Task<IReadOnlyList<Motor365ParameterDraft>> ListAsync(DateTimeOffset? before, CancellationToken ct) =>
        await Drafts.AsNoTracking().Where(x => !before.HasValue || x.CreatedAt < before)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Take(50).ToArrayAsync(ct);

    public async Task<IReadOnlyList<Motor365ParameterDraft>> PublishedAsync(CancellationToken ct) =>
        await Drafts.AsNoTracking().Where(x => x.PublishedVersion != null)
            .OrderByDescending(x => x.PublishedVersion).ToArrayAsync(ct);

    public async Task<IReadOnlyList<Motor365ParameterDraft>> PublishedContentAsync(string kind, CancellationToken ct) =>
        await Drafts.AsNoTracking().Where(x => x.ContentKind == kind && x.ContentVersion != null)
            .OrderByDescending(x => x.ContentVersion).ToArrayAsync(ct);

    public Task<bool> HasPublishedAsync(CancellationToken ct) =>
        Drafts.AnyAsync(x => x.PublishedVersion != null || x.ContentVersion != null, ct);

    public async Task<IReadOnlyList<MotorReviewerLicense>> VerifiedLicensesAsync(Guid userId, CancellationToken ct) =>
        await db.ProfessionalLicenses.AsNoTracking().Where(l =>
            l.Professional.Employee.UserId == userId && l.Professional.Employee.Status == "Active" &&
            l.Professional.Employee.DeletedAt == null && l.VerificationStatus == "Verified" &&
            l.ExpiresAt.HasValue && l.Number != null && l.Number.Trim() != "")
            .Select(l => new MotorReviewerLicense(l.Id, l.Professional.Employee.OrganizationId,
                l.Professional.ProfessionalTypeId, l.StateId, l.LicenseType, l.Number!, l.IssuedAt, l.ExpiresAt!.Value))
            .ToArrayAsync(ct);

    public void Add(Motor365ParameterDraft draft) => Drafts.Add(draft);
}
