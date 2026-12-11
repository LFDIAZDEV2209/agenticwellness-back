using CoppAddresd.Application.Features.Media;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Enums;
using CoppAddresd.Infrastructure.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace CoppAddresd.IntegrationTests;

public sealed partial class NutritionPlanWorkflowTests
{
    /// <summary>
    /// Regresión del incidente 10-12-2026 contra PostgreSQL real: dos medios
    /// comparten portada; cambiar la de uno no debe borrar el objeto de S3. La
    /// consulta <c>CountOtherReferencesAsync</c> se traduce a un único COUNT.
    /// </summary>
    [NutritionPostgresFact]
    public async Task Medios_PortadaCompartida_NoSeBorraAlCambiarLaDeUnaFila()
    {
        const string shared = "media/thumbnails/podcast-default.jpg";
        await using var db = Context();
        var repository = new MediaItemRepository(db);
        var a = new Domain.Entities.MediaItem { Id = Guid.NewGuid(), Title = "A", Author = "Equipo", MediaType = MediaType.Podcast,
            Category = MediaCategory.Biologia, StorageKey = "media/podcasts/a.mp3", ThumbnailKey = shared, Status = MediaStatus.Draft };
        var b = new Domain.Entities.MediaItem { Id = Guid.NewGuid(), Title = "B", Author = "Equipo", MediaType = MediaType.Podcast,
            Category = MediaCategory.Biologia, StorageKey = "media/podcasts/b.mp3", ThumbnailKey = shared, Status = MediaStatus.Draft };
        db.MediaItems.AddRange(a, b);
        await db.SaveChangesAsync();

        Assert.Equal(1, await repository.CountOtherReferencesAsync(shared, a.Id, CancellationToken.None));
        Assert.Equal(0, await repository.CountOtherReferencesAsync("media/podcasts/a.mp3", a.Id, CancellationToken.None));

        db.ChangeTracker.Clear();
        var storage = Substitute.For<IObjectStorageService>();
        var handler = new UpdateMediaItemCommandHandler(repository, storage, NullLogger<UpdateMediaItemCommandHandler>.Instance);
        UpdateMediaItemCommand Cover(Guid id, string title, string storageKey, string thumb) => new(id, title, null, "Equipo",
            MediaType.Podcast, MediaCategory.Biologia, storageKey, thumb, null, null, null, MediaStatus.Draft, 1, 0, 0);

        await handler.Handle(Cover(a.Id, "A", "media/podcasts/a.mp3", "media/thumbnails/a.jpg"), CancellationToken.None);
        await storage.DidNotReceive().DeleteObjectAsync(shared, Arg.Any<CancellationToken>());

        // La última fila que usaba la portada sí la libera.
        db.ChangeTracker.Clear();
        await handler.Handle(Cover(b.Id, "B", "media/podcasts/b.mp3", "media/thumbnails/b.jpg"), CancellationToken.None);
        await storage.Received(1).DeleteObjectAsync(shared, Arg.Any<CancellationToken>());
    }
}
