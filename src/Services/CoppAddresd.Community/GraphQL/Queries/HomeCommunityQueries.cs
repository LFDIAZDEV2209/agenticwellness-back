using System.Globalization;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Community.Entities;
using CoppAddresd.Community.Persistence;
using CoppAddresd.Community.Security;
using CoppAddresd.Community.Storage;
using HotChocolate;
using HotChocolate.Authorization;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Community.GraphQL.Queries;

/// <summary>Datos mínimos de una publicación del feed general para el Inicio del paciente.</summary>
public sealed record HomeCommunityPreview(Guid Id, string Excerpt, string AuthorName, DateTime PublishedAt, bool Pinned, string ImageUrl);

/// <summary>Datos mínimos de un evento de club para el Inicio del paciente.</summary>
public sealed record HomeCommunityEventPreview(Guid Id, Guid ClubId, string ClubName, string Title, DateTime StartsAt);

public sealed partial class CommunityQuery
{
    private const int HomeExcerptLength = 160;
    private static readonly TimeSpan HomePostWindow = TimeSpan.FromDays(30);

    /// <summary>Una publicación con imagen vigente, fijada por moderación primero y luego por fecha.</summary>
    [Authorize]
    public async Task<HomeCommunityPreview?> HomeCommunityHighlight(
        [Service] CommunityDbContext db, [Service] IHttpContextAccessor http, [Service] IObjectStorageService storage,
        [Service] IConfiguration config, [Service] StorageSignatureService signer, CancellationToken ct)
    {
        if (!await CanReadHomeCommunityAsync(db, http, ct)) return null;
        var now = DateTime.UtcNow;
        var since = now - HomePostWindow;
        var selected = await HomeVisiblePosts(db, now)
            .Where(p => (p.ScheduledFor ?? p.CreatedAt) >= since
                && p.Type != PostType.Video && !string.IsNullOrWhiteSpace(p.ImageKey)
                // Las publicaciones antiguas de video pueden no tener Type.
                && !p.ImageKey!.ToLower().EndsWith(".mp4")
                && !p.ImageKey!.ToLower().EndsWith(".webm")
                && !p.ImageKey!.ToLower().EndsWith(".mov"))
            .OrderByDescending(p => p.Pinned)
            .ThenBy(p => p.Pinned ? p.PinnedOrder : 0)
            .ThenByDescending(p => p.ScheduledFor ?? p.CreatedAt)
            .ThenBy(p => p.Id)
            .Select(p => new { p.Id, p.Body, p.Profile!.DisplayName, PublishedAt = p.ScheduledFor ?? p.CreatedAt, p.Pinned, p.ImageKey })
            .FirstOrDefaultAsync(ct);
        if (selected is null) return null;
        var imageUrl = await PostImageUrlResolver.ResolveAsync(selected.ImageKey, storage, config, signer, ct);
        return !string.IsNullOrWhiteSpace(imageUrl)
            ? new(selected.Id, HomeExcerpt(selected.Body), selected.DisplayName, selected.PublishedAt, selected.Pinned, imageUrl)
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

    /// <summary>Próximos tres eventos de clubes públicos o de clubes propios con membresía activa.</summary>
    [Authorize]
    public async Task<IReadOnlyList<HomeCommunityEventPreview>?> HomeCommunityEvents(
        [Service] CommunityDbContext db, [Service] IHttpContextAccessor http, CancellationToken ct)
    {
        if (CurrentUserId(http) is not { } userId || !await CanReadHomeCommunityAsync(db, http, ct))
            return null;

        var now = DateTime.UtcNow;
        var memberships = db.ClubMembers.AsNoTracking().Where(m =>
            m.Profile!.UserId == userId && m.Status == ClubMemberStatus.Activo);
        return await db.ClubEvents.AsNoTracking()
            .Where(e => e.StartsAt >= now
                && (e.Status == ClubEventStatus.Abierto || e.Status == ClubEventStatus.Lleno)
                && e.Club!.Status == ClubStatus.Activo
                && (e.Club.Visibility == ClubVisibility.Publico || memberships.Any(m => m.ClubId == e.ClubId)))
            .OrderBy(e => e.StartsAt)
            .ThenBy(e => e.Id)
            .Take(3)
            .Select(e => new HomeCommunityEventPreview(e.Id, e.ClubId, e.Club!.Name, e.Title, e.StartsAt))
            .ToListAsync(ct);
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
