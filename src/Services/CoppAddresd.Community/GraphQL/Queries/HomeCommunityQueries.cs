using System.Globalization;
using CoppAddresd.Community.Entities;
using CoppAddresd.Community.Persistence;
using HotChocolate;
using HotChocolate.Authorization;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Community.GraphQL.Queries;

/// <summary>Datos mínimos de una publicación del feed general para el Inicio del paciente.</summary>
public sealed record HomeCommunityPreview(Guid Id, string Excerpt, string AuthorName, DateTime PublishedAt, bool Pinned);

public sealed partial class CommunityQuery
{
    private const int HomeExcerptLength = 160;
    private static readonly TimeSpan HomePostWindow = TimeSpan.FromDays(30);

    /// <summary>Una publicación vigente, fijada por moderación primero y luego por fecha.</summary>
    [Authorize]
    public async Task<HomeCommunityPreview?> HomeCommunityHighlight(
        [Service] CommunityDbContext db, [Service] IHttpContextAccessor http, CancellationToken ct)
    {
        if (!await CanReadHomeCommunityAsync(db, http, ct)) return null;
        var now = DateTime.UtcNow;
        var since = now - HomePostWindow;
        var selected = await HomeVisiblePosts(db, now)
            .Where(p => (p.ScheduledFor ?? p.CreatedAt) >= since)
            .OrderByDescending(p => p.Pinned)
            .ThenBy(p => p.Pinned ? p.PinnedOrder : 0)
            .ThenByDescending(p => p.ScheduledFor ?? p.CreatedAt)
            .ThenBy(p => p.Id)
            .Select(p => new { p.Id, p.Body, p.Profile!.DisplayName, PublishedAt = p.ScheduledFor ?? p.CreatedAt, p.Pinned })
            .FirstOrDefaultAsync(ct);
        return selected is not null
            ? new(selected.Id, HomeExcerpt(selected.Body), selected.DisplayName, selected.PublishedAt, selected.Pinned)
            : null;
    }

    /// <summary>Revalida la visibilidad del original al abrirlo desde Inicio.</summary>
    [Authorize]
    public async Task<Post?> HomeCommunityPost(
        Guid id, [Service] CommunityDbContext db, [Service] IHttpContextAccessor http, CancellationToken ct)
    {
        if (id == Guid.Empty || !await CanReadHomeCommunityAsync(db, http, ct)) return null;
        return await WithPostThread(HomeVisiblePosts(db, DateTime.UtcNow))
            .FirstOrDefaultAsync(p => p.Id == id, ct);
    }

    // El DbContext ya aplica bloqueos bidireccionales del visor inicializado por
    // el middleware. No consultar clubes, segmentos, piezas futuras ni perfiles inactivos.
    private static IQueryable<Post> HomeVisiblePosts(CommunityDbContext db, DateTime utcNow) =>
        db.Posts.AsNoTracking().Where(p => p.DeletedAt == null && p.ClubId == null
            && (p.Destination == null || p.Destination == PostDestination.TodasLasComunidades)
            && p.Profile!.Status == ProfileStatus.Active
            && p.CreatedAt <= utcNow && (p.ScheduledFor == null || p.ScheduledFor <= utcNow)
            && !string.IsNullOrWhiteSpace(p.Body));

    private static async Task<bool> CanReadHomeCommunityAsync(
        CommunityDbContext db, IHttpContextAccessor http, CancellationToken ct)
    {
        if (http.HttpContext?.User.HasClaim("aud", "app") != true || CurrentUserId(http) is not { } userId
            || userId == Guid.Empty) return false;
        // Un paciente sin perfil aún puede ver contenido general. Leer Inicio no crea su perfil.
        return !await db.Profiles.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(p => p.UserId == userId && p.Status != ProfileStatus.Active, ct);
    }

    private static string HomeExcerpt(string body)
    {
        var normalized = string.Join(' ', body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var text = new StringInfo(normalized);
        return text.LengthInTextElements > HomeExcerptLength
            ? text.SubstringByTextElements(0, HomeExcerptLength - 1).TrimEnd() + "…"
            : normalized;
    }
}
